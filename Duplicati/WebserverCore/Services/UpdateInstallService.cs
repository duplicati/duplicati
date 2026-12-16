// Copyright (C) 2026, The Duplicati Team
// https://duplicati.com, hello@duplicati.com
// 
// Permission is hereby granted, free of charge, to any person obtaining a 
// copy of this software and associated documentation files (the "Software"), 
// to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, 
// and/or sell copies of the Software, and to permit persons to whom the 
// Software is furnished to do so, subject to the following conditions:
// 
// The above copyright notice and this permission notice shall be included in 
// all copies or substantial portions of the Software.
// 
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS 
// OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY, 
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE 
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER 
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING 
// FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.


using System.Diagnostics;
using Duplicati.Library.AutoUpdater;
using UpdateInfo = Duplicati.Library.AutoUpdater.UpdateInfo;
using Duplicati.Library.Logging;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Downloads an update, hands it to the update helper and stops the host so the helper can install it
/// </summary>
public class UpdateInstallService : IUpdateInstallService
{
    private static readonly string LOGTAG = Log.LogTagFromType<UpdateInstallService>();

    /// <summary>
    /// How long to wait for the service wrapper to be terminated before giving up
    /// </summary>
    private static readonly TimeSpan ParentExitTimeout = TimeSpan.FromMinutes(2);
    /// <summary>
    /// How long a supervised server waits to be stopped before concluding the helper failed
    /// </summary>
    private static readonly TimeSpan SupervisedStopTimeout = TimeSpan.FromMinutes(10);
    /// <summary>
    /// How long the console cannot ask again for a version whose install failed, so a failing install
    /// does not repeat on every reconnect
    /// </summary>
    internal static readonly TimeSpan FailedVersionRetryDelay = TimeSpan.FromHours(24);
    /// <summary>
    /// How often an install that waits for the queue checks whether the queue has become idle
    /// </summary>
    private static readonly TimeSpan DefaultIdlePollInterval = TimeSpan.FromSeconds(30);

    private readonly Connection _connection;
    private readonly UpdatePollThread _updatePollThread;
    private readonly IQueueRunnerService _queueRunnerService;
    private readonly LiveControls _liveControls;
    private readonly IApplicationSettings _applicationSettings;
    private readonly object _lock = new();
    private CancellationTokenSource? _cts;
    private readonly Lazy<HostEnvironment> _host;
    private readonly Lazy<UpdateInstallSupport> _support;
    private readonly Lazy<UpdateInstallSupport> _restartSupport;
    /// <summary>
    /// The version whose install last failed, and when; guarded by <see cref="_lock"/>
    /// </summary>
    private (string Version, DateTime At)? _lastFailure;
    /// <summary>
    /// The version an install waits for an idle queue to install; guarded by <see cref="_lock"/>
    /// </summary>
    private string? _waitingForIdleVersion;
    /// <summary>
    /// Downloads and hands over the update; replaced by tests
    /// </summary>
    private readonly Func<UpdateInfo, PackageEntry, CancellationToken, Task> _runInstall;
    /// <summary>
    /// How often an install that waits for the queue checks whether the queue has become idle
    /// </summary>
    private readonly TimeSpan _idlePollInterval;

    public UpdateInstallService(Connection connection, UpdatePollThread updatePollThread, IQueueRunnerService queueRunnerService, LiveControls liveControls, IApplicationSettings applicationSettings)
        : this(connection, updatePollThread, queueRunnerService, liveControls, applicationSettings, null, null, null)
    {
    }

    /// <summary>
    /// Creates the service, with the support verdict, the install itself and the idle poll interval replaced by tests
    /// </summary>
    internal UpdateInstallService(Connection connection, UpdatePollThread updatePollThread, IQueueRunnerService queueRunnerService, LiveControls liveControls, IApplicationSettings applicationSettings,
        UpdateInstallSupport? support, Func<UpdateInfo, PackageEntry, CancellationToken, Task>? runInstall, TimeSpan? idlePollInterval)
    {
        _connection = connection;
        _updatePollThread = updatePollThread;
        _queueRunnerService = queueRunnerService;
        _liveControls = liveControls;
        _applicationSettings = applicationSettings;
        _host = new Lazy<HostEnvironment>(() => HostEnvironment.Detect(applicationSettings.Origin, Environment.GetCommandLineArgs().Skip(1)));
        _support = support != null
            ? new Lazy<UpdateInstallSupport>(() => support)
            : new Lazy<UpdateInstallSupport>(() => UpdateInstallSupport.Evaluate(_host.Value));
        _restartSupport = new Lazy<UpdateInstallSupport>(() => UpdateInstallSupport.EvaluateRestart(_host.Value));
        _runInstall = runInstall ?? RunInstallAsync;
        _idlePollInterval = idlePollInterval ?? DefaultIdlePollInterval;
        _updatePollThread.UpdateFound += OnUpdateFound;
    }

    public HostEnvironment Host => _host.Value;
    public UpdateInstallSupport Support => _support.Value;
    public UpdateInstallSupport RestartSupport => _restartSupport.Value;
    public bool InProgress { get; private set; }

    public void BeginInstall()
    {
        UpdateInfo update;
        PackageEntry package;
        CancellationTokenSource cts;

        lock (_lock)
        {
            if (InProgress)
                throw new ConflictException("An update install is already in progress");

            if (!Support.Supported)
                throw new ConflictException(Support.Reason ?? "Automatic installation is not supported");

            update = _connection.ApplicationSettings.UpdatedVersion
                ?? throw new ConflictException("No update is available");

            if (UpdaterManager.TryParseVersion(update.Version) <= UpdaterManager.TryParseVersion(UpdaterManager.SelfVersion.Version))
                throw new ConflictException("The available update is not newer than the running version");

            package = update.FindPackage()
                ?? throw new ConflictException("The update has no package for this installation");

            if (IsTaskRunning())
                throw new ConflictException("A task is running; wait for it to finish before installing the update");

            cts = _cts = new CancellationTokenSource();
            InProgress = true;
            _updatePollThread.BeginExternalInstall();
        }

        Log.WriteInformationMessage(LOGTAG, "UpdateInstallStarted", "Installing update {0}; host: {1}", update.Displayname, Host.Describe());
        Task.Run(() => _runInstall(update, package, cts.Token));
    }

    public async Task<ConsoleUpdateInstallResult> InstallLatestForConsoleAsync(CancellationToken cancellationToken)
    {
        if (!Support.Supported)
            throw new ConflictException(Support.Reason ?? "Automatic installation is not supported");

        lock (_lock)
        {
            if (InProgress)
                return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.Installing, _connection.ApplicationSettings.UpdatedVersion?.Version ?? "");
            if (_waitingForIdleVersion != null)
                return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.WaitingForIdle, _waitingForIdleVersion);
        }

        UpdateInfo? update;
        try
        {
            update = await Task.Run(CheckForNewerUpdate).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            throw new UpdateInstallException("Checking for updates took too long", ex);
        }
        var selfVersion = UpdaterManager.SelfVersion.Version ?? "";
        if (update == null)
            return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.UpToDate, selfVersion);

        return InstallOrWaitForIdle(update, "The console");
    }

    /// <summary>
    /// Installs an update found by the update check, when automatic installs are switched on
    /// </summary>
    /// <param name="update">The update the check found</param>
    private void OnUpdateFound(UpdateInfo update)
    {
        if (!_connection.ApplicationSettings.AutoInstallUpdates)
            return;

        if (!Support.Supported)
        {
            Log.WriteInformationMessage(LOGTAG, "UpdateAutoInstallUnsupported", "Automatic installs are switched on, but {0} cannot be installed here: {1}", update.Displayname, Support.Reason);
            return;
        }

        lock (_lock)
            if (InProgress || _waitingForIdleVersion != null)
                return;

        try
        {
            InstallOrWaitForIdle(update, "The automatic install");
        }
        catch (ConflictException ex)
        {
            Log.WriteInformationMessage(LOGTAG, "UpdateAutoInstallSkipped", "{0} is not installed automatically: {1}", update.Displayname, ex.Message);
        }
    }

    /// <summary>
    /// Installs the update right away when the queue is idle, and otherwise as soon as it becomes idle
    /// </summary>
    /// <param name="update">The update to install, newer than the running version</param>
    /// <param name="requester">Who asked for the install, for the log</param>
    /// <returns>What was done with the request</returns>
    private ConsoleUpdateInstallResult InstallOrWaitForIdle(UpdateInfo update, string requester)
    {
        if (update.FindPackage() == null)
            throw new ConflictException($"The update {update.Displayname} has no package for this installation");

        lock (_lock)
        {
            if (_lastFailure is { } failure
                && string.Equals(failure.Version, update.Version, StringComparison.Ordinal)
                && failure.At + FailedVersionRetryDelay > DateTime.UtcNow)
                throw new ConflictException($"The install of {update.Displayname} failed at {failure.At:u}; it is not retried before {failure.At + FailedVersionRetryDelay:u}");

            if (_waitingForIdleVersion != null)
                return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.WaitingForIdle, _waitingForIdleVersion);

            if (IsBusy())
            {
                _waitingForIdleVersion = update.Version ?? "";
                Log.WriteInformationMessage(LOGTAG, "UpdateInstallWaitingForIdle", "{0} asked to install {1}; waiting for the running tasks to finish", requester, update.Displayname);
                Task.Run(InstallWhenIdleAsync);
                return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.WaitingForIdle, _waitingForIdleVersion);
            }
        }

        Log.WriteInformationMessage(LOGTAG, "UpdateInstallRequested", "{0} asked to install {1}", requester, update.Displayname);
        BeginInstall();
        return new ConsoleUpdateInstallResult(ConsoleUpdateInstallStatus.Installing, update.Version ?? "");
    }

    /// <summary>
    /// Checks the configured update channel, and records the update the same way the poll thread does
    /// </summary>
    /// <returns>The update when it is newer than the running version, otherwise null</returns>
    private UpdateInfo? CheckForNewerUpdate()
    {
        if (!Enum.TryParse<Duplicati.Library.AutoUpdater.ReleaseType>(_connection.ApplicationSettings.UpdateChannel, true, out var channel)
            || channel == Duplicati.Library.AutoUpdater.ReleaseType.Unknown)
            channel = AutoUpdateSettings.DefaultUpdateChannel;

        var lastError = (Exception?)null;
        Action<Exception> onError = ex => lastError = ex;
        UpdateInfo? update;
        UpdaterManager.OnError += onError;
        try
        {
            update = UpdaterManager.CheckForUpdate(channel);
        }
        finally
        {
            UpdaterManager.OnError -= onError;
        }

        if (update == null)
        {
            // Every manifest url failing reads as "no update"; that must not be reported to the console as up to date
            if (lastError != null)
                throw new UpdateInstallException($"Checking for updates failed: {lastError.Message}", lastError);
            return null;
        }

        if (UpdaterManager.TryParseVersion(update.Version) <= UpdaterManager.TryParseVersion(UpdaterManager.SelfVersion.Version))
            return null;

        _connection.ApplicationSettings.UpdatedVersion = update;
        return update;
    }

    /// <summary>
    /// True when a task runs or waits in the queue, so an install would interrupt or delay a backup
    /// </summary>
    private bool IsBusy()
        => IsTaskRunning() || _queueRunnerService.GetCurrentTasks().Count > 0;

    /// <summary>
    /// True when any task runs
    /// </summary>
    private bool IsTaskRunning()
        => _queueRunnerService.GetActiveTasks().Count > 0;

    /// <summary>
    /// Starts the waiting install once the queue is idle
    /// </summary>
    private async Task InstallWhenIdleAsync()
    {
        try
        {
            while (!_applicationSettings.ApplicationExit.IsCancellationRequested)
            {
                await Task.Delay(_idlePollInterval, _applicationSettings.ApplicationExit).ConfigureAwait(false);
                if (IsBusy() || InProgress)
                    continue;

                try
                {
                    BeginInstall();
                    return;
                }
                catch (ConflictException) when (IsBusy())
                {
                    // A task started between the check and the install; wait for it as well
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.WriteWarningMessage(LOGTAG, "UpdateInstallFailed", ex, "The waiting update install failed: {0}", ex.Message);
            RegisterFailure(ex.Message);
        }
        finally
        {
            lock (_lock)
                _waitingForIdleVersion = null;
        }
    }

    public void BeginRestart()
    {
        CancellationTokenSource cts;
        lock (_lock)
        {
            if (InProgress)
                throw new ConflictException("An update install or restart is already in progress");
            if (!RestartSupport.Supported)
                throw new ConflictException(RestartSupport.Reason ?? "Restarting is not supported");
            // Running tasks would be stopped, and waiting tasks are only kept in memory
            if (IsBusy())
                throw new ConflictException("A task is running or waiting; wait for the queue to be empty before restarting");

            cts = _cts = new CancellationTokenSource();
            InProgress = true;
        }

        Log.WriteInformationMessage(LOGTAG, "ServerRestartStarted", "Restarting the server; host: {0}", Host.Describe());
        Task.Run(() => RunRestartAsync(cts.Token));
    }

    private async Task RunRestartAsync(CancellationToken token)
    {
        var paused = false;
        var exiting = false;

        try
        {
            var updatesFolder = PendingInstallStore.GetUpdatesFolder(DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ReadWritePermissionSet));

            paused = PauseForHelper();

            var request = UpdateLaunchRequest.ForRestart(
                version: UpdaterManager.SelfVersion.Version ?? "",
                packageTypeId: UpdaterManager.PackageTypeId ?? "",
                host: Host,
                installDir: UpdaterManager.INSTALLATIONDIR,
                helperSourcePath: UpdateInstallSupport.HelperPath,
                updatesFolder: updatesFolder,
                portableMode: DataFolderManager.PORTABLE_MODE,
                finalCheck: () =>
                {
                    if (token.IsCancellationRequested)
                        return "The restart was cancelled";
                    if (IsBusy())
                        return "A task started while the restart was being prepared";
                    return null;
                });

            var launched = await UpdateHelperLauncher.LaunchAsync(request, m => Log.WriteInformationMessage(LOGTAG, "UpdateHelper", m), token).ConfigureAwait(false);

            _connection.RegisterNotification(
                NotificationType.Information,
                "Restarting",
                "Duplicati is restarting",
                null, null, "server:restarting", null, "ServerRestarting", null,
                (self, all) => all.FirstOrDefault(x => x.Action == "server:restarting") ?? self);

            exiting = true;
            await StopHostAsync(launched, updatesFolder, true).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.WriteInformationMessage(LOGTAG, "ServerRestartCancelled", "The restart was cancelled");
            DismissRestartingNotification();
            RegisterRestartFailure("The restart was cancelled");
            exiting = false;
        }
        catch (Exception ex)
        {
            Log.WriteWarningMessage(LOGTAG, "ServerRestartFailed", ex, "The restart failed: {0}", ex.Message);
            DismissRestartingNotification();
            RegisterRestartFailure(ex.Message);
            exiting = false;
        }
        finally
        {
            if (!exiting)
            {
                if (paused)
                    _liveControls.Resume();

                lock (_lock)
                {
                    InProgress = false;
                    _cts?.Dispose();
                    _cts = null;
                }
            }
        }
    }

    public void CancelInstall()
    {
        lock (_lock)
        {
            if (!InProgress)
                throw new ConflictException("No update install or restart is in progress");
            _cts?.Cancel();
        }
    }

    /// <summary>
    /// Gets the signed manifest text for the update, so the helper can verify the package against it.
    /// The update may have been found by an earlier process, in which case the manifest is downloaded again.
    /// </summary>
    /// <param name="update">The update being installed</param>
    /// <returns>The signed manifest text</returns>
    private string ResolveSignedManifest(UpdateInfo update)
    {
        var manifest = UpdaterManager.LastUpdateCheckManifest;
        if (manifest != null && string.Equals(UpdaterManager.LastUpdateCheckVersion?.Version, update.Version, StringComparison.Ordinal))
            return manifest;

        if (!Enum.TryParse<Duplicati.Library.AutoUpdater.ReleaseType>(_connection.ApplicationSettings.UpdateChannel, true, out var channel))
            channel = Duplicati.Library.AutoUpdater.ReleaseType.Unknown;

        var fresh = UpdaterManager.CheckForUpdate(channel);
        manifest = UpdaterManager.LastUpdateCheckManifest;
        if (fresh == null || manifest == null || !string.Equals(fresh.Version, update.Version, StringComparison.Ordinal))
            throw new UpdateInstallException($"The signed manifest for {update.Version} could not be retrieved; check for updates again and retry");

        return manifest;
    }

    private async Task RunInstallAsync(UpdateInfo update, PackageEntry package, CancellationToken token)
    {
        var paused = false;
        var exiting = false;
        var lastDownloadError = (Exception?)null;
        Action<Exception> onError = ex => lastDownloadError = ex;

        try
        {
            var updatesFolder = PendingInstallStore.GetUpdatesFolder(DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ReadWritePermissionSet));
            var packagePath = Path.Combine(updatesFolder, package.GetFilename());
            var signedManifest = ResolveSignedManifest(update);

            SetState(UpdatePollerStates.Downloading, 0);
            UpdaterManager.OnError += onError;
            bool downloaded;
            try
            {
                downloaded = UpdaterManager.DownloadUpdate(update, package, packagePath, p => SetState(UpdatePollerStates.Downloading, p));
            }
            finally
            {
                UpdaterManager.OnError -= onError;
            }

            if (!downloaded)
                throw new UpdateInstallException("The update package could not be downloaded", lastDownloadError);

            token.ThrowIfCancellationRequested();
            SetState(UpdatePollerStates.Verifying, 1);

            var length = new FileInfo(packagePath).Length;
            if (length != package.Length)
                throw new UpdateInstallException($"The downloaded package has length {length}, expected {package.Length}");

            token.ThrowIfCancellationRequested();
            SetState(UpdatePollerStates.LaunchingHelper, 1);

            paused = PauseForHelper();

            var request = new UpdateLaunchRequest(
                PackagePath: packagePath,
                PackageLength: package.Length,
                PackageSha256: package.SHA256,
                PackageTypeId: UpdaterManager.PackageTypeId,
                SignedManifest: signedManifest,
                TargetVersion: update.Version ?? "",
                CurrentVersion: UpdaterManager.SelfVersion.Version ?? "",
                Host: Host,
                InstallDir: UpdaterManager.INSTALLATIONDIR,
                HelperSourcePath: UpdateInstallSupport.HelperPath,
                WaitPids: Host.GetWaitPids(),
                TerminatePids: Host.GetTerminatePids(),
                UpdatesFolder: updatesFolder,
                MsiProperties: WindowsMsiProperties.Derive(Host, UpdaterManager.INSTALLATIONDIR),
                PortableMode: DataFolderManager.PORTABLE_MODE,
                FinalCheck: () =>
                {
                    if (token.IsCancellationRequested)
                        return "The update install was cancelled";
                    if (IsTaskRunning())
                        return "A task started while the update was being prepared";
                    return null;
                },
                RestartOnly: false);

            var launched = await UpdateHelperLauncher.LaunchAsync(request, m => Log.WriteInformationMessage(LOGTAG, "UpdateHelper", m), token).ConfigureAwait(false);

            SetState(UpdatePollerStates.Installing, 1);
            _connection.RegisterNotification(
                NotificationType.Information,
                "Installing update",
                $"Duplicati is restarting to install {update.Displayname}",
                null, null, "update:installing", null, "UpdateInstalling", null,
                (self, all) => all.FirstOrDefault(x => x.Action == "update:installing") ?? self);

            exiting = true;
            await StopHostAsync(launched, updatesFolder, false).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Log.WriteInformationMessage(LOGTAG, "UpdateInstallCancelled", "The update install was cancelled");
            RegisterFailure("The update install was cancelled");
        }
        catch (Exception ex)
        {
            Log.WriteWarningMessage(LOGTAG, "UpdateInstallFailed", ex, "The update install failed: {0}", ex.Message);
            RegisterFailure(ex.Message);
            // A task that started while the helper was prepared aborts the install without anything being wrong with the version
            if (!IsBusy())
                RecordFailedVersion(update.Version);
            exiting = false;
        }
        finally
        {
            if (!exiting)
            {
                if (paused)
                    _liveControls.Resume();

                lock (_lock)
                {
                    InProgress = false;
                    _cts?.Dispose();
                    _cts = null;
                }
                _updatePollThread.EndExternalInstall();
            }
        }
    }

    /// <summary>
    /// Keeps new tasks from starting while the helper is prepared, unless the server is already paused
    /// </summary>
    /// <returns>True if this call paused the server, so the pause must be ended if the helper is not told to go</returns>
    private bool PauseForHelper()
    {
        if (_liveControls.IsPaused)
            return false;

        _liveControls.Pause(false);
        // The pause is stored, and the new instance would start paused. It only has to keep tasks
        // from starting until this process exits, so the stored value is cleared and the pause
        // stays in memory. This happens before the helper is told to go, because a supervised
        // server can be stopped as soon as the helper has been told.
        _connection.ApplicationSettings.PausedUntil = null;
        return true;
    }

    /// <summary>
    /// Makes the host process go away, so the helper can replace the files or start the application again
    /// </summary>
    /// <param name="launched">The launched helper</param>
    /// <param name="updatesFolder">The updates folder</param>
    /// <param name="restartOnly">True if the helper only restarts the application</param>
    private async Task StopHostAsync(UpdateLaunchResult launched, string updatesFolder, bool restartOnly)
    {
        var purpose = restartOnly ? "restart" : "update";
        if (Host.ServerExitsWhenParentExits)
        {
            // Tell the wrapper not to respawn us, in case it is new enough to understand; the helper terminates it regardless
            try
            {
                Console.Out.WriteLine(HostEnvironment.ServiceWrapperUpdatePendingLine);
                Console.Out.Flush();
            }
            catch { }

            var deadline = DateTime.UtcNow + ParentExitTimeout;
            while (IsRunning(Host.ParentPid) && DateTime.UtcNow < deadline)
                await Task.Delay(500).ConfigureAwait(false);

            if (IsRunning(Host.ParentPid))
                throw new UpdateInstallException("The service wrapper was not stopped by the update helper; nothing was changed");

            Log.WriteInformationMessage(LOGTAG, "UpdateInstallExit", "The service wrapper has exited, stopping for the {0}", purpose);
            _applicationSettings.SignalApplicationExit();
            return;
        }

        if (Host.ServerExitsBySelf)
        {
            Log.WriteInformationMessage(LOGTAG, "UpdateInstallExit", "Stopping for the {0}", purpose);
            _applicationSettings.SignalApplicationExit();
            return;
        }

        // Supervised by systemd: the helper stops the unit. If that does not happen, report the failure instead of hanging.
        Log.WriteInformationMessage(LOGTAG, "UpdateInstallExit", "Waiting for the update helper to stop the service");
        var waitUntil = DateTime.UtcNow + SupervisedStopTimeout;
        while (DateTime.UtcNow < waitUntil && !_applicationSettings.ApplicationExit.IsCancellationRequested)
        {
            await Task.Delay(1000).ConfigureAwait(false);
            if (!IsRunning(launched.HelperPid))
            {
                var result = PendingInstallStore.ReadResult(launched.Record.ResultFile);
                PendingInstallStore.Delete(updatesFolder);
                throw new UpdateInstallException(result?.Error ?? "The update helper exited before the service was stopped");
            }
        }

        if (!_applicationSettings.ApplicationExit.IsCancellationRequested)
        {
            PendingInstallStore.Delete(updatesFolder);
            throw new UpdateInstallException("The update helper did not stop the service in time");
        }
    }

    public void CompletePendingInstall()
    {
        Task.Run(async () =>
        {
            try
            {
                var dataFolder = DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly);
                var updatesFolder = Path.Combine(dataFolder, UpdateHelperProtocol.UpdatesFolderName);
                var record = Directory.Exists(updatesFolder) ? PendingInstallStore.Read(updatesFolder) : null;
                if (record == null)
                {
                    // Without a record nothing else ends the notification a previous instance stored
                    DismissRestartingNotification();
                    return;
                }

                if (record.RestartOnly)
                    Log.WriteInformationMessage(LOGTAG, "ServerRestartCompleting", "Completing the restart of {0}", record.PreviousVersion);
                else
                    Log.WriteInformationMessage(LOGTAG, "UpdateInstallCompleting", "Completing the install of {0} started by {1}", record.TargetVersion, record.PreviousVersion);
                var currentVersion = UpdaterManager.SelfVersion.Version ?? "";
                var result = await UpdateInstallCompletion.CompleteAsync(updatesFolder, record, currentVersion, m => Log.WriteInformationMessage(LOGTAG, "UpdateInstallCompletion", m), _applicationSettings.ApplicationExit).ConfigureAwait(false);

                if (record.RestartOnly)
                {
                    // The notification was stored by the previous instance and is no longer true
                    DismissRestartingNotification();
                    if (result.Success)
                    {
                        Log.WriteInformationMessage(LOGTAG, "ServerRestarted", "The server was restarted");
                        _connection.RegisterNotification(
                            NotificationType.Information,
                            "Restarted",
                            "Duplicati was restarted",
                            null, null, "server:restarted", null, "ServerRestarted", null,
                            (self, all) => all.FirstOrDefault(x => x.Action == "server:restarted") ?? self);
                    }
                    else
                    {
                        Log.WriteWarningMessage(LOGTAG, "ServerRestartFailed", null, "The restart failed in stage {0}: {1}", result.Stage, result.Error);
                        RegisterRestartFailure($"{result.Error} (stage: {result.Stage}); the log is in {result.LogFile}");
                    }
                }
                else if (result.Success)
                {
                    Log.WriteInformationMessage(LOGTAG, "UpdateInstalled", "Updated to {0}", currentVersion);
                    _connection.RegisterNotification(
                        NotificationType.Information,
                        "Update installed",
                        $"Duplicati was updated to {UpdaterManager.SelfVersion.Displayname}",
                        null, null, "update:installed", null, "UpdateInstalled", null,
                        (self, all) => all.FirstOrDefault(x => x.Action == "update:installed") ?? self);

                    // The recorded update is now installed, drop the offer
                    var recorded = _connection.ApplicationSettings.UpdatedVersion;
                    if (recorded != null && UpdaterManager.TryParseVersion(recorded.Version) <= UpdaterManager.TryParseVersion(currentVersion))
                        _connection.ApplicationSettings.UpdatedVersion = null;
                }
                else
                {
                    Log.WriteWarningMessage(LOGTAG, "UpdateInstallFailed", null, "The update to {0} failed in stage {1}: {2}", record.TargetVersion, result.Stage, result.Error);
                    RecordFailedVersion(record.TargetVersion);
                    RegisterFailure($"{result.Error} (stage: {result.Stage}{(result.RolledBack ? ", the previous version was restored" : "")}); the log is in {result.LogFile}");
                }
            }
            catch (Exception ex)
            {
                Log.WriteWarningMessage(LOGTAG, "UpdateInstallCompletionFailed", ex, "Failed to complete a pending update install: {0}", ex.Message);
            }
        });
    }

    /// <summary>
    /// Remembers that the install of a version failed, so the console does not start it again right away
    /// </summary>
    /// <param name="version">The version that failed to install</param>
    private void RecordFailedVersion(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
            return;
        lock (_lock)
            _lastFailure = (version, DateTime.UtcNow);
    }

    private void SetState(UpdatePollerStates state, double progress)
        => _updatePollThread.SetExternalInstallState(state, progress);

    private void DismissRestartingNotification()
    {
        foreach (var notification in _connection.GetNotifications().Where(x => x.Action == "server:restarting"))
            _connection.DismissNotification(notification.ID);
    }

    private void RegisterRestartFailure(string message)
        => _connection.RegisterNotification(
            NotificationType.Error,
            "Restart failed",
            message,
            null, null, "server:restart-failed", null, "ServerRestartFailed", null,
            (self, all) => all.FirstOrDefault(x => x.Action == "server:restart-failed") ?? self);

    private void RegisterFailure(string message)
        => _connection.RegisterNotification(
            NotificationType.Error,
            "Update failed",
            message,
            null, null, "update:failed", null, "UpdateInstallFailed", null,
            (self, all) => all.FirstOrDefault(x => x.Action == "update:failed") ?? self);

    private static bool IsRunning(int pid)
    {
        if (pid <= 0)
            return false;
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
