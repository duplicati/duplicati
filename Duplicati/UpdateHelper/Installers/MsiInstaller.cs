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
using System.Text;
using System.Threading;
using Duplicati.Library.AutoUpdater;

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

        return null;
    }

    public void Install(UpdateJob job)
    {
        var logFile = Path.Combine(Path.GetDirectoryName(job.LogFile) ?? Path.GetTempPath(), "msiexec.log");
        var elevated = ProcessInfo.IsPrivileged();

        // The package sits in a folder the user can write to. Holding it open without write or delete sharing
        // keeps it from being changed or replaced between this check and msiexec reading it.
        using var hold = new FileStream(job.PackagePath, FileMode.Open, FileAccess.Read, FileShare.Read);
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
        psi.Arguments = BuildArguments(job.PackagePath, logFile, job.MsiProperties);

        log.Write($"Running: {MsiExecPath} {psi.Arguments} (elevated: {elevated})");

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start msiexec");
        if (!p.WaitForExit(TimeSpan.FromMinutes(30)))
        {
            try { p.Kill(); } catch { }
            throw new TimeoutException("msiexec did not complete within 30 minutes");
        }

        log.Write($"msiexec exit code {p.ExitCode}, log in {logFile}");
        if (p.ExitCode == ERROR_INSTALL_USEREXIT)
            throw new InvalidOperationException("The installation was cancelled at the elevation prompt");
        if (p.ExitCode != ERROR_SUCCESS && p.ExitCode != ERROR_SUCCESS_REBOOT_REQUIRED)
            throw new InvalidOperationException($"msiexec failed with exit code {p.ExitCode}, see {logFile}");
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
    /// <param name="logFile">The path msiexec writes its log to</param>
    /// <param name="properties">The properties to set</param>
    /// <returns>The arguments to start msiexec with</returns>
    internal static string BuildArguments(string packagePath, string logFile, IReadOnlyDictionary<string, string> properties)
    {
        var sb = new StringBuilder();
        sb.Append("/i ").Append(QuotePath(packagePath));
        sb.Append(" /qn /norestart /l*v ").Append(QuotePath(logFile));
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
