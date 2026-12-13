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

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Logging;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;
using Avalonia.Threading;
using CoCoL;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Logging;

namespace Duplicati.GUI.TrayIcon
{
    public class AvaloniaRunner : TrayIconBase
    {
        private static readonly string LOGTAG = Log.LogTagFromType<AvaloniaRunner>();
        private AvaloniaApp? application;
        private bool closed = false;
        private ProcessBasedActionDelay actionDelayer = new ProcessBasedActionDelay();
        /// <summary>
        /// The native notification support, if available; created on first use
        /// </summary>
        private Library.Interface.INativeNotifier? notifierInstance = null;
        /// <summary>
        /// Only attempt to load the notifier once
        /// </summary>
        private bool hasAttemptedNotifierLoad = false;
        private IEnumerable<AvaloniaMenuItem> menuItems = Enumerable.Empty<AvaloniaMenuItem>();
        private int _disposed;
        private int _exitCalled;

        public override void Init(string[] args)
        {
            base.Init(args);
        }

        protected override Task UpdateUIStateAsync(Action action)
            => RunOnUIThreadAsync(action);


        internal Task RunOnUIThreadAsync(Action action)
        {
            if (_disposed != 0)
                return Task.CompletedTask;

            return actionDelayer.ExecuteActionAsync(() =>
              {
                  try
                  {
                      if (_disposed != 0)
                      {
                          return;
                      }
                      RunOnUIThreadInternal(action);
                  }
                  catch (Exception ex)
                  {
                      Log.WriteErrorMessage(LOGTAG, "AvaloniaRunOnUIThreadFailed", ex, "Failed to run action on UI thread");
                      throw;
                  }
              });
        }

        private void RunOnUIThreadInternal(Action action)
        {

            if (closed)
                return;

            if (_disposed != 0)
                return;

            if (Dispatcher.UIThread.CheckAccess())
                action();
            else
                Dispatcher.UIThread.Post(action);
        }

        protected override void RegisterStatusUpdateCallback()
        {
            Program.Connection.OnStatusUpdated += this.OnStatusUpdatedAsync;
        }

        #region implemented abstract members of Duplicati.GUI.TrayIcon.TrayIconBase
        protected override void Run(string[] args)
        {
            var lifetime = new ClassicDesktopStyleApplicationLifetime()
            {
                Args = args,
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            lifetime.Startup += (_, _) => CheckForAppInitialized(lifetime);



            var builder = AppBuilder
                .Configure(() => new AvaloniaApp() { Name = AutoUpdateSettings.AppName })
                .UsePlatformDetect()
                .With(new MacOSPlatformOptions() { ShowInDock = false })
                .SetupWithLifetime(lifetime);

#if DEBUG
            builder = builder.LogToTrace();
#else
            if (Environment.GetEnvironmentVariable("DEBUG_AVALONIA") == "1")
                Logger.Sink = new ConsoleLogSink(LogEventLevel.Information);
            else if (Environment.GetEnvironmentVariable("DEBUG_AVALONIA") == "2")
                Logger.Sink = new ConsoleLogSink(LogEventLevel.Verbose);
#endif

            application = builder.Instance as AvaloniaApp;
            if (application == null)
                throw new InvalidOperationException("Failed to create Avalonia app");
            application.SetMenu(menuItems);
            application.Configure();

            // An installer asks the Restart Manager to close the programs that use the files it
            // replaces. The tray icon has no visible window, and the end of the session is not
            // seen by Avalonia then, so without this the old version keeps running after an update
            if (OperatingSystem.IsWindows())
                Microsoft.Win32.SystemEvents.SessionEnded += OnSessionEnded;

            try
            {
                lifetime.Start(args);
            }
            catch (NullReferenceException)
            {
                //Ignoring exception that can happen while Avalonia is finalizing on shutdown.
            }
            finally
            {
                if (OperatingSystem.IsWindows())
                    Microsoft.Win32.SystemEvents.SessionEnded -= OnSessionEnded;
            }

        }

        /// <summary>
        /// Exits the tray icon, and the server it hosts, when Windows ends the session for it
        /// </summary>
        private void OnSessionEnded(object? sender, Microsoft.Win32.SessionEndedEventArgs e)
            => InvokeExit();

        private async void CheckForAppInitialized(IClassicDesktopStyleApplicationLifetime lifetime)
        {
            Exception? lastEx = null;

            // Jump out of the UI thread, ot ensure that the check is done with posting to the UI thread,
            // as opposed to just calling the method directly
            await Task.Delay(100).ConfigureAwait(false);

            // Wait for the app to be initialized, max 5 seconds, after the app has announced it is initialized
            var tcs = new TaskCompletionSource<bool>();
            for (var i = 1; i < 10; i++)
            {
                try
                {
                    // Try a no-op to see if the app is really initialized
                    RunOnUIThreadInternal(() => tcs.TrySetResult(true));
                    await Task.WhenAny(Task.Delay(500), tcs.Task).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    lastEx = ex;
                }

                if (tcs.Task.IsCompletedSuccessfully)
                    break;

                await Task.Delay(100 * i).ConfigureAwait(false);
            }

            if (tcs.Task.IsCompletedSuccessfully)
            {
                // Check if we need to show the password prompt
                if (Program.PasswordStorage.NeedsPasswordPrompt)
                    ShowPasswordPromptAsync(lifetime).FireAndForget();

                actionDelayer.SignalStart();
            }
            else
            {
                Log.WriteErrorMessage(LOGTAG, "AvaloniaInitFailed", lastEx, "Failed to initialize Avalonia app");
                try
                {
                    lifetime.Shutdown();
                }
                catch (Exception shutdownEx)
                {
                    Log.WriteErrorMessage(LOGTAG, "AvaloniaShutdownFailed", shutdownEx, "Failed to shutdown Avalonia app");
                }
            }
        }

        private async Task ShowPasswordPromptAsync(IClassicDesktopStyleApplicationLifetime lifetime)
        {
            try
            {
                var res = await PasswordPrompt.ShowPasswordDialogAsync(isChangePassword: false).ConfigureAwait(false);

                if (!res)
                {
                    RunOnUIThreadInternal(() =>
                    {
                        try
                        {
                            lifetime.Shutdown();
                        }
                        catch { }
                    });
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.WriteErrorMessage(LOGTAG, "PasswordPromptFailed", ex, "Failed to show password prompt");
                RunOnUIThreadInternal(() =>
                {
                    try
                    {
                        lifetime.Shutdown();
                    }
                    catch { }
                });
            }
        }

        protected override IMenuItem CreateMenuItem(string text, MenuIcons icon, Action callback, IList<IMenuItem>? subitems)
        {
            return new AvaloniaMenuItem(this, text, icon, callback, subitems);
        }

        private Library.Interface.INativeNotifier? TryLoadNotifier()
        {
            if (hasAttemptedNotifierLoad)
                return notifierInstance;

            // Only try to load the notifier once
            hasAttemptedNotifierLoad = true;

            // Avalonia's TrayIcon has no notification support of its own, so the
            // notification is shown with platform specific code
            try
            {
                // The Toast implementation requires Windows 10 build 17763 or later
                if (OperatingSystem.IsWindows() && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
                    this.notifierInstance = Library.Snapshots.Windows.WindowsShimLoader.NewNativeNotifier();
                else if (OperatingSystem.IsMacOS())
                    this.notifierInstance = new MacOSRumpNotifier();
                else if (OperatingSystem.IsLinux())
                    this.notifierInstance = new LinuxDBusNotifier();

                if (this.notifierInstance != null)
                {
                    // Clicking the notification opens the status window, same as
                    // clicking the tray icon. ShowStatusWindow only performs an HTTP
                    // request and launches the browser, so it is safe to call from
                    // whatever thread the activation callback arrives on.
                    this.notifierInstance.NotificationClicked = () => ShowStatusWindow();
                }
            }
            catch (Exception ex)
            {
                Log.WriteWarningMessage(LOGTAG, "NotificationLoadFailed", ex, "Failed to load notification implementation");
            }

            return notifierInstance;
        }

        public override void NotifyUser(string title, string message, NotificationType type)
        {
            try
            {
                var notifier = TryLoadNotifier();
                if (notifier == null)
                    return;

                var level = type switch
                {
                    NotificationType.Warning => Library.Interface.NativeNotificationLevel.Warning,
                    NotificationType.Error => Library.Interface.NativeNotificationLevel.Error,
                    _ => Library.Interface.NativeNotificationLevel.Information,
                };

                // The INativeNotifier implementations are non-blocking, so this
                // is safe to call on the UI thread
                notifier.Notify(level, title, message);
            }
            catch (Exception ex)
            {
                // Never let a failed notification take down the tray icon; toasts can
                // be unavailable (e.g. notifications disabled, missing WinRT support)
                Log.WriteWarningMessage(LOGTAG, "NotificationFailed", ex, "Failed to show notification: {0}", title);
            }
        }

        protected override void Exit()
        {
            if (Interlocked.CompareExchange(ref _exitCalled, 1, 0) != 0)
                return;

            actionDelayer.Cancel();

            RunOnUIThreadInternal(() =>
            {
                this.closed = true;
                try
                {
                    this.application?.Shutdown();
                }
                catch { }
            });

        }

        protected override void SetIcon(TrayIcons icon)
        {
            UpdateUIStateAsync(() => this.application?.SetIcon(icon)).FireAndForget();
        }

        protected override void SetTooltip(string text)
        {
            UpdateUIStateAsync(() => this.application?.SetTooltip(text)).FireAndForget();
        }

        protected override void SetMenu(IEnumerable<IMenuItem> items)
        {
            if (_disposed != 0 || _exitCalled != 0)
            {
                return;
            }
            this.menuItems = items.Select(i => (AvaloniaMenuItem)i);
            if (this.application != null)
                UpdateUIStateAsync(() => this.application?.SetMenu(menuItems)).FireAndForget();
        }

        public override void Dispose()
        {
            if (Interlocked.CompareExchange(ref _disposed, 1, 0) != 0)
                return;
            actionDelayer.Dispose();
        }
        #endregion

        internal static string GetThemePath()
        {
            var isDark = string.Equals(Application.Current?.ActualThemeVariant.ToString(), "Dark", StringComparison.OrdinalIgnoreCase);

            if (OperatingSystem.IsMacOS())
                return isDark ? "macos/dark" : "macos/light";
            if (OperatingSystem.IsWindows())
                return "windows";

            // Linux
            return "linux";
        }

        private static Dictionary<string, Bitmap> BitmapCache = new Dictionary<string, Bitmap>();
        internal static Bitmap LoadBitmap(string iconName)
        {
            if (BitmapCache.TryGetValue(iconName, out var bitmap))
                return bitmap;

            return BitmapCache[iconName] = new Bitmap(AssetLoader.Open(new Uri($"avares://{Assembly.GetExecutingAssembly().FullName}/Assets/icons/{GetThemePath()}/" + iconName)));
        }

        private static Dictionary<string, WindowIcon> IconCache = new Dictionary<string, WindowIcon>();
        internal static WindowIcon LoadIcon(string iconName)
        {
            if (IconCache.TryGetValue(iconName, out var icon))
                return icon;

            return IconCache[iconName] = new WindowIcon(LoadBitmap(iconName));
        }
    }

    public class AvaloniaMenuItem : IMenuItem
    {

        public string Text { get; private set; }
        public Action Callback { get; private set; }
        public IList<IMenuItem>? SubItems { get; private set; }
        public bool Enabled { get; private set; }
        public MenuIcons Icon { get; private set; }
        public bool IsDefault { get; private set; }
        public bool Hidden { get; private set; }
        private NativeMenuItem? nativeMenuItem;
        private readonly AvaloniaRunner parent;

        public AvaloniaMenuItem(AvaloniaRunner parent, string text, MenuIcons icon, Action callback, IList<IMenuItem>? subitems)
        {
            if (subitems != null && subitems.Count > 0)
                throw new NotImplementedException("So far not needed.");

            this.parent = parent;
            this.Text = text;
            this.Callback = callback;
            this.SubItems = subitems;
            this.Enabled = true;
            this.Icon = icon;
        }

        #region IMenuItem implementation
        public void SetText(string text)
        {
            this.Text = text;
            if (nativeMenuItem != null)
                parent.RunOnUIThreadAsync(() => nativeMenuItem.Header = text).FireAndForget();
        }

        public void SetIcon(MenuIcons icon)
        {
            this.Icon = icon;
            if (nativeMenuItem != null)
                parent.RunOnUIThreadAsync(() => this.UpdateIcon()).FireAndForget();
        }

        /// <summary>
        /// Performs unguarded update of the icon, ensure calling thread is UI
        /// and the nativeMenuItem has been set
        /// </summary>
        private void UpdateIcon()
        {
            if (nativeMenuItem == null)
                return;

            nativeMenuItem.Icon = this.Icon switch
            {
                MenuIcons.Status => AvaloniaRunner.LoadBitmap("context-menu-open.png"),
                MenuIcons.Quit => AvaloniaRunner.LoadBitmap("context-menu-quit.png"),
                MenuIcons.Pause => AvaloniaRunner.LoadBitmap("context-menu-pause.png"),
                MenuIcons.Resume => AvaloniaRunner.LoadBitmap("context-menu-resume.png"),
                MenuIcons.Reconnect => AvaloniaRunner.LoadBitmap("context-menu-reconnect.png"),
                MenuIcons.ChangePassword => AvaloniaRunner.LoadBitmap("context-menu-change-password.png"),
                _ => null
            };
        }

        public void SetEnabled(bool isEnabled)
        {
            this.Enabled = isEnabled;
            if (nativeMenuItem != null)
                parent.RunOnUIThreadAsync(() => nativeMenuItem.IsEnabled = this.Enabled).FireAndForget();
        }

        public void SetDefault(bool value)
        {
            this.IsDefault = value;
            // Not currently supported by Avalonia,
            // used to set the menu bold on Windows to indicate the default entry
        }

        public void SetHidden(bool hidden)
        {
            this.Hidden = hidden;
            if (nativeMenuItem != null)
                parent.RunOnUIThreadAsync(() => nativeMenuItem.IsVisible = !this.Hidden).FireAndForget();

        }
        #endregion

        public NativeMenuItem GetNativeItem()
        {
            if (this.nativeMenuItem == null)
            {
                this.nativeMenuItem = new NativeMenuItem(Text)
                {
                    IsEnabled = Enabled
                };

                this.UpdateIcon();
                this.nativeMenuItem.Click += (_, _) =>
                {
                    Callback();
                };
            }
            return this.nativeMenuItem;
        }
    }

    public class AvaloniaApp : Application
    {
        private Avalonia.Controls.TrayIcon? trayIcon;

        private List<AvaloniaMenuItem>? menuItems;

        /// <summary>
        /// The tooltip for the server state, or <c>null</c> before the first state
        /// </summary>
        private string? tooltip;

        public override void Initialize()
        {
        }

        public void SetTooltip(string text)
        {
            // Never null: the macOS backend throws on a null tooltip
            this.tooltip = text;
            if (this.trayIcon != null)
                this.trayIcon.ToolTipText = text;
        }

        public void SetIcon(TrayIcons icon)
        {
            //There are calls before the icon is created
            if (this.trayIcon == null)
                return;

            MacOSProperties.SetIsTemplateIcon(this.trayIcon, true);
            switch (icon)
            {
                case TrayIcons.IdleError:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal-error.png");
                    break;
                case TrayIcons.IdleWarning:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal-warning.png");
                    break;
                case TrayIcons.Paused:
                case TrayIcons.PausedError:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal-pause.png");
                    break;
                case TrayIcons.Running:
                case TrayIcons.RunningError:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal-running.png");
                    break;
                case TrayIcons.Idle:
                default:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal.png");
                    break;
                case TrayIcons.Disconnected:
                    this.trayIcon.Icon = AvaloniaRunner.LoadIcon("normal-disconnected.png");
                    break;
            }
        }

        public void Configure()
        {
            this.Name = Duplicati.Library.AutoUpdater.AutoUpdateSettings.AppName;
            if (this.trayIcon != null)
                this.trayIcon.ToolTipText = this.tooltip ?? this.Name;
        }

        public void SetMenu(IEnumerable<AvaloniaMenuItem> menuItems)
        {
            this.menuItems = menuItems.ToList();
            if (trayIcon != null)
            {
                // Reuse the menu on Mac
                var menu = trayIcon.Menu ?? new NativeMenu();
                menu.Items.Clear();
                foreach (var item in this.menuItems)
                {
                    menu.Add(item.GetNativeItem());
                }
                trayIcon.Menu = menu;
                trayIcon.Clicked -= HandleTrayIconClick;
                trayIcon.Clicked += HandleTrayIconClick;
            }
        }

        private readonly ClickDebouncer _clickDebouncer = new ClickDebouncer();

        private void HandleTrayIconClick(object? sender, EventArgs e)
        {
            if (_clickDebouncer.ShouldProcessClick())
            {
                this.menuItems?.FirstOrDefault(x => x.IsDefault)?.Callback();
            }
        }

        public void Shutdown()
        {
            try
            {
                if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                {
                    desktop.Shutdown();
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"AVALALONIA desktop.Shutdown() failed because of {ex}");
            }

        }

        public override void OnFrameworkInitializationCompleted()
        {
            RequestedThemeVariant = ThemeVariant.Default;

            Styles.Add(new FluentTheme());

            var icon = AvaloniaRunner.LoadIcon("normal.png");
            // Avalonia 12.1+ pushes the tooltip and menu to the native layer on attach.
            // The macOS backend throws on a null tooltip, and binds the native menu
            // to a private NativeMenu if none is set, which makes any later menu
            // assignment fail with "The menu being updated does not match".
            // Both must therefore be set before the icon is attached in SetIcons.
            this.trayIcon = new Avalonia.Controls.TrayIcon()
            {
                Icon = icon,
                ToolTipText = this.tooltip ?? this.Name ?? AutoUpdateSettings.AppName,
                Menu = new NativeMenu()
            };

            // Handle being loaded with menu items
            if (menuItems != null)
                this.SetMenu(menuItems);

            // Register tray icons to be removed on application shutdown
            var icons = new Avalonia.Controls.TrayIcons { trayIcon };
            Avalonia.Controls.TrayIcon.SetIcons(this, icons);

            base.OnFrameworkInitializationCompleted();
        }
    }

    internal class ConsoleLogSink(LogEventLevel minLevel) : ILogSink
    {
        private readonly LogEventLevel _minLevel = minLevel;

        public bool IsEnabled(LogEventLevel level, string area)
            => level >= _minLevel;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate)
            => Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
            => Console.WriteLine($"Avalonia [{level}]: {source} {messageTemplate} {string.Join(" ", propertyValues)}");
    }

}
