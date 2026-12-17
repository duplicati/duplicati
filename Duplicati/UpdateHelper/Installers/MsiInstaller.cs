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


using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Duplicati.Library.AutoUpdater;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.UpdateHelper.Installers;

/// <summary>
/// Installs an MSI package with msiexec; the installer stops and starts the Windows service itself
/// </summary>
internal sealed class MsiInstaller(HelperLog log) : IInstaller
{
    /// <summary>
    /// Exit code for success
    /// </summary>
    private const int ERROR_SUCCESS = 0;
    /// <summary>
    /// Exit code for success where a reboot was requested, but suppressed
    /// </summary>
    private const int ERROR_SUCCESS_REBOOT_REQUIRED = 3010;
    /// <summary>
    /// Exit code when the user declined the elevation prompt
    /// </summary>
    private const int ERROR_INSTALL_USEREXIT = 1602;
    /// <summary>
    /// The global mutex held while an install runs
    /// </summary>
    private const string MsiExecuteMutex = @"Global\_MSIExecute";

    public bool CanRollback => false;
    public bool RestartHandled => false;
    public IReadOnlyList<string> CleanupPaths => [];

    public string? Prepare(UpdateJob job)
    {
        if (!OperatingSystem.IsWindows())
            return "MSI packages are only supported on Windows";
        if (!File.Exists(MsiExecPath))
            return $"msiexec not found at {MsiExecPath}";
        if (!ProcessInfo.IsPrivileged() && !job.InteractiveSession)
            return "Administrator privileges are required to install the MSI package and no interactive session is available";
        if (IsInstallerBusy())
            return "Another installation is in progress";

        // Checked again on the open package in Install; done here as well so a package that
        // cannot be installed is refused while the running instance is still up
        try
        {
            using var package = OpenPackage(job.PackagePath);
            ResolveLocalPath(package.SafeFileHandle);
        }
        catch (Exception ex)
        {
            return $"The package cannot be installed from {job.PackagePath}: {ex.Message}";
        }

        return null;
    }

    public void Install(UpdateJob job)
    {
        var logFile = GetLogFile();
        var elevated = ProcessInfo.IsPrivileged();

        // The package sits in a folder the user can write to. Holding it open without write or delete sharing
        // keeps it from being changed or replaced between this check and msiexec reading it.
        // msiexec is given the resolved path of the open file, as it can refuse a path that goes through a junction.
        using var hold = OpenPackage(job.PackagePath);
        var packagePath = ResolveLocalPath(hold.SafeFileHandle);
        var problem = PackageVerifier.VerifyContent(hold, job);
        if (problem != null)
            throw new InvalidOperationException($"The package changed after it was verified: {problem}");

        var psi = new ProcessStartInfo(MsiExecPath)
        {
            UseShellExecute = !elevated,
            CreateNoWindow = true,
        };
        if (!elevated)
            psi.Verb = "runas";

        // Not ArgumentList: it quotes a property with a space in its value as "NAME=value",
        // which msiexec rejects by showing its help dialog
        psi.Arguments = BuildArguments(packagePath, logFile, job.MsiProperties);

        log.Write($"Running: {MsiExecPath} {psi.Arguments} (elevated: {elevated})");

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start msiexec");
        if (!p.WaitForExit(TimeSpan.FromMinutes(30)))
        {
            try { p.Kill(); } catch { }
            throw new TimeoutException("msiexec did not complete within 30 minutes");
        }

        log.Write($"msiexec exit code {p.ExitCode}, log in {logFile ?? "(none)"}");
        if (p.ExitCode == ERROR_INSTALL_USEREXIT)
            throw new InvalidOperationException("The installation was cancelled at the elevation prompt");
        if (p.ExitCode != ERROR_SUCCESS && p.ExitCode != ERROR_SUCCESS_REBOOT_REQUIRED)
            throw new InvalidOperationException($"msiexec failed with exit code {p.ExitCode}" + (logFile == null ? "" : $", see {logFile}"));
    }

    public void Rollback(UpdateJob job)
    {
    }

    /// <summary>
    /// Builds the msiexec command line for a silent install.
    /// msiexec parses its command line itself and only accepts a property with spaces in its value
    /// when the quotes are around the value, as in NAME="value", not around the whole argument.
    /// </summary>
    /// <param name="packagePath">The path to the MSI package</param>
    /// <param name="logFile">The path msiexec writes its log to, or null for no log</param>
    /// <param name="properties">The properties to set</param>
    /// <returns>The arguments to start msiexec with</returns>
    internal static string BuildArguments(string packagePath, string? logFile, IReadOnlyDictionary<string, string> properties)
    {
        var sb = new StringBuilder();
        sb.Append("/i ").Append(QuotePath(packagePath));
        sb.Append(" /qn /norestart");
        if (logFile != null)
            sb.Append(" /l*v ").Append(QuotePath(logFile));
        sb.Append(" REBOOT=ReallySuppress");

        foreach (var kv in properties)
        {
            if (!IsPropertyName(kv.Key))
                throw new ArgumentException($"Invalid MSI property name: {kv.Key}");

            // A quote inside a quoted value is written as two quotes
            sb.Append(' ').Append(kv.Key).Append("=\"").Append(kv.Value.Replace("\"", "\"\"")).Append('"');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Wraps a path in quotes
    /// </summary>
    /// <param name="path">The path to quote</param>
    /// <returns>The quoted path</returns>
    private static string QuotePath(string path)
    {
        if (path.Contains('"'))
            throw new ArgumentException($"Invalid path: {path}");

        return $"\"{path}\"";
    }

    /// <summary>
    /// Checks that a name is an MSI property identifier, so it cannot be read as a switch or as several arguments
    /// </summary>
    /// <param name="name">The name to check</param>
    /// <returns><c>true</c> if the name is a valid property name</returns>
    private static bool IsPropertyName(string name)
    {
        if (string.IsNullOrEmpty(name) || !(char.IsAsciiLetter(name[0]) || name[0] == '_'))
            return false;

        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_' || c == '.'))
                return false;

        return true;
    }

    /// <summary>
    /// Gets the path for the msiexec log. It is in the Windows log folder, as msiexec runs as administrator
    /// and can refuse to write a log to a path that goes through a junction.
    /// The file is replaced by each install.
    /// </summary>
    /// <returns>The path, or null if the folder is missing, as msiexec fails if it cannot write the log</returns>
    private static string? GetLogFile()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Logs");
        return Directory.Exists(folder) ? Path.Combine(folder, "Duplicati-update-msiexec.log") : null;
    }

    /// <summary>
    /// Opens the package so it cannot be written, renamed or deleted while the stream is open
    /// </summary>
    /// <param name="path">The package path</param>
    /// <returns>The open package</returns>
    private static FileStream OpenPackage(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.Read);

    /// <summary>
    /// Gets the path of an open file with all links resolved, in the form msiexec accepts
    /// </summary>
    /// <param name="handle">The open file</param>
    /// <returns>The path, starting with a drive letter</returns>
    internal static string ResolveLocalPath(SafeFileHandle handle)
    {
        // The size includes the terminating null character when the buffer is too small, and excludes it on success
        var buffer = new char[512];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        if (length >= buffer.Length)
        {
            buffer = new char[length];
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        }
        if (length == 0 || length >= buffer.Length)
            throw new IOException($"The path of the package could not be resolved (error {Marshal.GetLastPInvokeError()})");

        var path = StripDrivePrefix(new string(buffer, 0, (int)length));

        // A volume mounted in a folder keeps that folder in the resolved path
        for (var dir = Path.GetDirectoryName(path); dir != null && Path.GetDirectoryName(dir) != null; dir = Path.GetDirectoryName(dir))
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The folder {dir} is a link or a mount point");

        return path;
    }

    /// <summary>
    /// Removes the <c>\\?\</c> prefix, which msiexec does not accept, and refuses paths that are not on a local drive
    /// </summary>
    /// <param name="path">The resolved path</param>
    /// <returns>The path, starting with a drive letter</returns>
    internal static string StripDrivePrefix(string path)
    {
        const string Prefix = @"\\?\";
        var local = path.StartsWith(Prefix, StringComparison.Ordinal) ? path.Substring(Prefix.Length) : path;
        if (local.Length < 4 || !char.IsAsciiLetter(local[0]) || local[1] != ':' || local[2] != '\\')
            throw new IOException($"The package is not on a local drive: {path}");

        return local;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] char[] path, uint pathLength, uint flags);

    private static string MsiExecPath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "msiexec.exe");

    private static bool IsInstallerBusy()
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var m = Mutex.OpenExisting(MsiExecuteMutex);
            // The mutex exists while an install runs; try to take it without waiting
            if (m.WaitOne(0))
            {
                m.ReleaseMutex();
                return false;
            }
            return true;
        }
        catch (WaitHandleCannotBeOpenedException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }
    }
}
