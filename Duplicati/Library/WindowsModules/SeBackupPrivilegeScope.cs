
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
using Vanara.PInvoke;
using Vanara.Security.AccessControl;
using static Vanara.PInvoke.AdvApi32;
using static Vanara.PInvoke.Kernel32;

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
        public required SafeHTOKEN Token { get; init; }
        /// <summary>
        /// The state of the privilege before the first scope enabled it
        /// </summary>
        public required TOKEN_PRIVILEGES OriginalState { get; init; }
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
    /// The privileges that scopes have enabled
    /// </summary>
    private static readonly Dictionary<SystemPrivilege, EnabledPrivilege> _enabled = [];

    /// <summary>
    /// The privilege this scope uses
    /// </summary>
    private readonly SystemPrivilege _privilege;
    /// <summary>
    /// Indicates whether the scope has been disposed.
    /// </summary>
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="SeBackupPrivilegeScope"/> class,
    /// and enables the SeBackupPrivilege for the current process.
    /// </summary>
    public SeBackupPrivilegeScope()
        : this(SystemPrivilege.Backup)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="SeBackupPrivilegeScope"/> class
    /// for another privilege, named as in <see cref="SystemPrivilege"/>, such as "Shutdown".
    /// This is used to test the scope without the backup privilege.
    /// </summary>
    /// <param name="privilegeName">The name of the privilege</param>
    public SeBackupPrivilegeScope(string privilegeName)
        : this(Enum.Parse<SystemPrivilege>(privilegeName))
    {
    }

    /// <summary>
    /// Enables the privilege, or counts this scope as another user of it
    /// </summary>
    /// <param name="privilege">The privilege to enable</param>
    private SeBackupPrivilegeScope(SystemPrivilege privilege)
    {
        _privilege = privilege;
        lock (_lock)
        {
            if (_enabled.TryGetValue(privilege, out var enabled))
            {
                enabled.Users++;
                return;
            }

            const TokenAccess Access = TokenAccess.TOKEN_ADJUST_PRIVILEGES | TokenAccess.TOKEN_QUERY;

            if (!OpenProcessToken(GetCurrentProcess(), Access, out var token))
                throw Win32Error.GetLastError().GetException()
                   ?? new Win32Exception(Marshal.GetLastWin32Error());

            var originalState = token.AdjustPrivilege(privilege, PrivilegeAttributes.SE_PRIVILEGE_ENABLED);

            // Even if AdjustPrivilege "succeeds", we must verify it worked:
            if (Win32Error.GetLastError() == Win32Error.ERROR_NOT_ALL_ASSIGNED)
            {
                token.Dispose();
                throw new InvalidOperationException($"{privilege} privilege is not available or cannot be enabled.");
            }

            _enabled[privilege] = new EnabledPrivilege { Token = token, OriginalState = originalState, Users = 1 };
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
                enabled.Token.AdjustPrivileges(enabled.OriginalState);
            }
            finally
            {
                enabled.Token.Dispose();
            }
        }
    }
}
