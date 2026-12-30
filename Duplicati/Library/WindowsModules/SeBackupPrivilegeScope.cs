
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
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.Library.WindowsModules;

/// <summary>
/// A scope that enables the SeBackupPrivilege for the current process.
/// This privilege is required to read files that are not accessible
/// due to access control restrictions, such as files owned by other users.
/// The privilege is set on the process token, which all running tasks share, so
/// the first scope enables it and the last scope to be disposed restores it.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SeBackupPrivilegeScope : IDisposable
{
    /// <summary>
    /// The enabled privileges of the process, shared by the scopes that use them
    /// </summary>
    private sealed class EnabledPrivilege
    {
        /// <summary>
        /// The token handle for the current process
        /// </summary>
        public required SafeAccessTokenHandle Token { get; init; }
        /// <summary>
        /// The state of the privilege before the first scope enabled it
        /// </summary>
        public required TokenPrivileges OriginalState { get; init; }
        /// <summary>
        /// The number of scopes that use the privilege
        /// </summary>
        public int Users { get; set; }
    }

    /// <summary>
    /// The lock that guards the enabled privileges
    /// </summary>
    private static readonly object _lock = new();
    /// <summary>
    /// The privileges that scopes have enabled. Windows ignores the case of a privilege name,
    /// so the names are compared the same way and one privilege is not counted as two.
    /// </summary>
    private static readonly Dictionary<string, EnabledPrivilege> _enabled = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The privilege this scope uses
    /// </summary>
    private readonly string _privilege;
    /// <summary>
    /// Indicates whether the scope has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeBackupPrivilegeScope"/> class,
    /// and enables the SeBackupPrivilege for the current process.
    /// </summary>
    public SeBackupPrivilegeScope()
        : this("Backup")
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SeBackupPrivilegeScope"/> class
    /// for another privilege, named without the "Se" and "Privilege" around it, such as "Shutdown".
    /// This is used to test the scope without the backup privilege.
    /// Enables the privilege, or counts this scope as another user of it.
    /// </summary>
    /// <param name="privilege">The name of the privilege</param>
    public SeBackupPrivilegeScope(string privilege)
    {
        _privilege = privilege;
        lock (_lock)
        {
            if (_enabled.TryGetValue(privilege, out var enabled))
            {
                enabled.Users++;
                return;
            }

            if (!LookupPrivilegeValueW(null, $"Se{privilege}Privilege", out var id))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out var token))
                throw new Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                var state = new TokenPrivileges { Count = 1, Id = id, Attributes = SE_PRIVILEGE_ENABLED };
                if (!AdjustTokenPrivileges(token, false, in state, Marshal.SizeOf<TokenPrivileges>(), out var originalState, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());

                // The call also succeeds when the process does not have the privilege
                if (Marshal.GetLastWin32Error() == ERROR_NOT_ALL_ASSIGNED)
                    throw new InvalidOperationException($"{privilege} privilege is not available or cannot be enabled.");

                _enabled[privilege] = new EnabledPrivilege { Token = token, OriginalState = originalState, Users = 1 };
            }
            catch
            {
                token.Dispose();
                throw;
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;
            _disposed = true;

            var enabled = _enabled[_privilege];
            if (--enabled.Users > 0)
                return;

            _enabled.Remove(_privilege);
            try
            {
                // Empty if the privilege was enabled before the first scope
                var state = enabled.OriginalState;
                if (state.Count > 0 && !AdjustTokenPrivileges(enabled.Token, false, in state, Marshal.SizeOf<TokenPrivileges>(), out _, out _))
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally
            {
                enabled.Token.Dispose();
            }
        }
    }

    private const uint TOKEN_QUERY = 0x0008;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint SE_PRIVILEGE_ENABLED = 0x0002;
    private const int ERROR_NOT_ALL_ASSIGNED = 1300;

    /// <summary>
    /// The TOKEN_PRIVILEGES structure with one privilege
    /// </summary>
    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct TokenPrivileges
    {
        public uint Count;
        public long Id;
        public uint Attributes;
    }

    [DllImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out SafeAccessTokenHandle token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool LookupPrivilegeValueW(string? systemName, string name, out long id);

    [DllImport("advapi32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool AdjustTokenPrivileges(SafeAccessTokenHandle token, bool disableAll, in TokenPrivileges newState, int previousStateSize, out TokenPrivileges previousState, out int returnedSize);
}
