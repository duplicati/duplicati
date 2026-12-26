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
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.Library.WindowsModules;

/// <summary>
/// Read-only stream with the contents of a file that is opened for backup, so the
/// permissions of the file are not checked when the SeBackupPrivilege is enabled.
/// The contents are read as from any other file. BackupRead is not used, as it returns
/// the alternate data streams and the parts of a sparse file as separate blocks.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class BackupDataStream : FileStream
{
    /// <summary>
    /// The size of the read buffer
    /// </summary>
    private const int BUFFER_SIZE = 64 * 1024;
    /// <summary>
    /// The access right to read the contents of a file
    /// </summary>
    private const uint FILE_READ_DATA = 0x1;
    /// <summary>
    /// The flag that opens the file for backup
    /// </summary>
    private const uint FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;

    /// <summary>
    /// Creates a new <see cref="BackupDataStream"/> for the specified file path.
    /// Note that the call context must have the SeBackupPrivilege enabled.
    /// </summary>
    /// <param name="path">The path to the file to read</param>
    public BackupDataStream(string path)
        : base(OpenForBackup(path), FileAccess.Read, BUFFER_SIZE)
    {
    }

    /// <summary>
    /// Opens a file for backup
    /// </summary>
    /// <param name="path">The path to the file to open</param>
    /// <returns>The handle of the file</returns>
    private static SafeFileHandle OpenForBackup(string path)
    {
        var handle = CreateFileW(path, FILE_READ_DATA, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;

        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error);
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);
}
