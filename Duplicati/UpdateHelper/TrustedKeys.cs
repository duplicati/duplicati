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
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Duplicati.Library.AutoUpdater;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.UpdateHelper;

/// <summary>
/// The keys that may sign update manifests: the keys built into the helper, or the OEM
/// key file in the install folder when present, mirroring the server's AutoUpdateSettings
/// </summary>
internal static class TrustedKeys
{
    /// <summary>
    /// The embedded resource holding the built-in keys, one RSAKeyValue XML string per line
    /// </summary>
    public const string EmbeddedResourceName = "AutoUpdateSignKeys.txt";
    /// <summary>
    /// The OEM key file that replaces the built-in keys, located in the install folder
    /// </summary>
    public const string OemKeyFilename = "oem-update-key.txt";

    private const uint UnixIfmtMask = 0xF000;
    private const uint UnixIfDir = 0x4000;
    private const uint UnixIfReg = 0x8000;
    private const uint UnixIfLnk = 0xA000;
    private const uint UnixModeGroupWrite = 0x0010;
    private const uint UnixModeOtherWrite = 0x0002;

    private const int UnixOpenReadOnly = 0;
    private const int UnixEperm = 1;
    private const int UnixEnoent = 2;
    private const int UnixEacces = 13;
    private const int UnixEnotdir = 20;
    private const int UnixEnosysLinux = 38;
    private static int UnixEnosys => OperatingSystem.IsMacOS() ? 78 : UnixEnosysLinux;
    private static int UnixEloop => OperatingSystem.IsMacOS() ? 62 : 40;

    private const int LinuxAtSymlinkNofollow = 0x100;
    private const int LinuxAtEmptyPath = 0x1000;
    private const uint LinuxStatxType = 0x00000001u;
    private const uint LinuxStatxMode = 0x00000002u;
    private const uint LinuxStatxUid = 0x00000008u;

    private const uint WinGenericRead = 0x80000000u;
    private const uint WinFileShareRead = 0x00000001u;
    private const uint WinFileShareWrite = 0x00000002u;
    private const uint WinFileShareDelete = 0x00000004u;
    private const uint WinOpenExisting = 3u;
    private const uint WinFileFlagBackupSemantics = 0x02000000u;
    private const uint WinFileFlagOpenReparsePoint = 0x00200000u;
    private const uint WinFileAttributeDirectory = 0x00000010u;
    private const uint WinFileAttributeReparsePoint = 0x00000400u;
    private const uint WinFileTypeDisk = 1u;
    private const uint WinVolumeNameNt = 0x2u;
    private const int WinErrorFileNotFound = 2;
    private const int WinErrorPathNotFound = 3;

    private readonly record struct UnixFileStatus(uint Mode, int Uid);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int UnixOpen(string pathname, int flags);

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int UnixOpenAt(int dirfd, string pathname, int flags);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "statx", SetLastError = true)]
    private static extern int LinuxStatxCall(int dirfd, string pathname, int flags, uint mask, out LinuxStatx buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int LinuxFstatX64(int fd, out LinuxStatX64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LinuxLstatX64(string pathname, out LinuxStatX64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "__fxstat", SetLastError = true)]
    private static extern int LinuxFxstatX64(int ver, int fd, out LinuxStatX64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "__lxstat", SetLastError = true)]
    private static extern int LinuxLxstatX64(int ver, string pathname, out LinuxStatX64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int LinuxFstatArm64(int fd, out LinuxStatArm64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int LinuxLstatArm64(string pathname, out LinuxStatArm64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "__fxstat", SetLastError = true)]
    private static extern int LinuxFxstatArm64(int ver, int fd, out LinuxStatArm64 buf);

    [SupportedOSPlatform("linux")]
    [DllImport("libc", EntryPoint = "__lxstat", SetLastError = true)]
    private static extern int LinuxLxstatArm64(int ver, string pathname, out LinuxStatArm64 buf);

    [SupportedOSPlatform("macos")]
    [DllImport("libc", EntryPoint = "fstat$INODE64", SetLastError = true)]
    private static extern int MacOSFstatInode64(int fd, out MacOSStat buf);

    [SupportedOSPlatform("macos")]
    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int MacOSLstatInode64(string pathname, out MacOSStat buf);

    [SupportedOSPlatform("macos")]
    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int MacOSFstatNative(int fd, out MacOSStat buf);

    [SupportedOSPlatform("macos")]
    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int MacOSLstatNative(string pathname, out MacOSStat buf);

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct LinuxStatx
    {
        [FieldOffset(0)] public uint stx_mask;
        [FieldOffset(8)] public ulong stx_attributes;
        [FieldOffset(20)] public uint stx_uid;
        [FieldOffset(28)] public ushort stx_mode;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct LinuxStatX64
    {
        [FieldOffset(8)] public ulong st_ino;
        [FieldOffset(24)] public uint st_mode;
        [FieldOffset(28)] public uint st_uid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct LinuxStatArm64
    {
        [FieldOffset(8)] public ulong st_ino;
        [FieldOffset(16)] public uint st_mode;
        [FieldOffset(24)] public uint st_uid;
    }

    [StructLayout(LayoutKind.Explicit, Size = 144)]
    private struct MacOSStat
    {
        [FieldOffset(4)] public ushort st_mode;
        [FieldOffset(8)] public ulong st_ino;
        [FieldOffset(16)] public uint st_uid;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateFileW")]
    private static extern SafeFileHandle WinCreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [SupportedOSPlatform("windows")]
    [StructLayout(LayoutKind.Sequential)]
    private struct WinByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileInformationByHandle")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WinGetFileInformationByHandle(SafeFileHandle hFile, out WinByHandleFileInformation lpFileInformation);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", SetLastError = true, EntryPoint = "GetFileType")]
    private static extern uint WinGetFileType(SafeFileHandle hFile);

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetFinalPathNameByHandleW")]
    private static extern uint WinGetFinalPathNameByHandle(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

    /// <summary>
    /// Loads the trusted keys for an installation
    /// </summary>
    /// <param name="log">The log</param>
    /// <param name="installDir">The install folder, searched for the OEM key file</param>
    /// <param name="packageTypeId">Optional package type ID of the job being verified</param>
    /// <returns>The keys</returns>
    public static IReadOnlyList<RsaPublicKey> Load(HelperLog log, string installDir, string? packageTypeId = null)
    {
        if (TryReadValidatedOemKeyText(log, installDir, packageTypeId, out var oemPath, out var oemText))
        {
            var oemKeys = Parse(oemText);
            if (oemKeys.Count == 0)
                throw RejectOemKey(log, $"The OEM signing key file {oemPath} does not contain any valid public keys");
            log.Write($"Using the signing keys from {oemPath}");
            return oemKeys;
        }

        return Parse(ReadEmbedded());
    }

    /// <summary>
    /// Returns true if <paramref name="packageTypeId"/> denotes a Unix system-level package format
    /// (.deb, .rpm, or .pkg) whose install directory is expected to be root-owned and not group-writable.
    /// </summary>
    /// <param name="packageTypeId">The package type identifier</param>
    /// <returns>True for Unix system package types</returns>
    internal static bool IsSystemPackageType(string? packageTypeId)
        => !string.IsNullOrWhiteSpace(packageTypeId)
           && (packageTypeId.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".rpm", StringComparison.OrdinalIgnoreCase)
               || packageTypeId.EndsWith(".pkg", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Returns true if a Unix file or directory owned by <paramref name="ownerUid"/> may be trusted
    /// for loading an OEM signing key. When <paramref name="requireRoot"/> is true (system package
    /// formats or a privileged helper), only root (UID 0) is trusted; otherwise root or the current
    /// user (<paramref name="currentUid"/>) is accepted.
    /// </summary>
    /// <param name="ownerUid">The numeric owner UID of the path</param>
    /// <param name="currentUid">The numeric UID of the current process</param>
    /// <param name="requireRoot">True if only root ownership is acceptable</param>
    /// <returns>True if the owner is trusted</returns>
    internal static bool IsTrustedUnixOwner(int ownerUid, int currentUid, bool requireRoot)
    {
        if (ownerUid < 0)
            return false;

        if (ownerUid == 0)
            return true;

        if (requireRoot)
            return false;

        return currentUid >= 0 && ownerUid == currentUid;
    }

    /// <summary>
    /// Reads the numeric owner UID of <paramref name="path"/> on Unix without following symlinks,
    /// using in-process <c>libc</c> calls. Returns null on Windows or on failure.
    /// </summary>
    /// <param name="path">The fully qualified path to inspect</param>
    /// <returns>The owner UID, or null if it could not be determined</returns>
    internal static int? GetUnixFileOwnerId(string path)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return null;

        var target = Path.TrimEndingDirectorySeparator(path);
        return TryGetUnixPathStatus(target, out var status, out _) ? status.Uid : null;
    }

    /// <summary>
    /// Validates <paramref name="installDir"/> and reads <see cref="OemKeyFilename"/> directly from
    /// an open handle when an OEM key file is present. If no OEM key file exists, returns false so the
    /// caller uses the embedded keys. If validation fails when an OEM key file exists or
    /// <paramref name="installDir"/> is not fully qualified, logs the reason and throws
    /// <see cref="InvalidOperationException"/> instead of silently falling back to embedded keys.
    /// Fully-qualified path validation runs on all platforms; Linux and macOS validate handle file type,
    /// write permissions, and owner UID; Windows validates single-handle open, regular disk files, and
    /// reparse points (without Windows owner/ACL checks); other Unix platforms fail closed if an OEM key exists.
    /// </summary>
    /// <param name="log">The helper log</param>
    /// <param name="installDir">The installation directory from the job</param>
    /// <param name="packageTypeId">Optional package type identifier of the job being verified</param>
    /// <param name="oemPath">The validated display path to <see cref="OemKeyFilename"/> on success</param>
    /// <param name="oemText">The UTF-8 text read from the validated OEM key handle on success</param>
    /// <returns>True if a validated OEM key file exists and its contents were read</returns>
    private static bool TryReadValidatedOemKeyText(HelperLog log, string installDir, string? packageTypeId, out string oemPath, out string? oemText)
    {
        oemPath = "";
        oemText = null;

        if (string.IsNullOrWhiteSpace(installDir))
            return false;

        if (!Path.IsPathFullyQualified(installDir))
            throw RejectOemKey(log, $"Refusing install folder that is not fully qualified: {installDir}");

        var fullInstallDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir));
        var oemDisplayPath = Path.Combine(fullInstallDir, OemKeyFilename);

        if (OperatingSystem.IsWindows())
            return TryReadValidatedOemKeyTextWindows(log, fullInstallDir, oemDisplayPath, out oemPath, out oemText);

        return TryReadValidatedOemKeyTextUnix(log, fullInstallDir, oemDisplayPath, packageTypeId, out oemPath, out oemText);
    }

    [SupportedOSPlatform("windows")]
    private static bool TryReadValidatedOemKeyTextWindows(HelperLog log, string fullInstallDir, string oemDisplayPath, out string oemPath, out string? oemText)
    {
        oemPath = "";
        oemText = null;

        using var fileHandle = WinCreateFile(
            oemDisplayPath,
            WinGenericRead,
            WinFileShareRead,
            IntPtr.Zero,
            WinOpenExisting,
            WinFileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (fileHandle.IsInvalid)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == WinErrorFileNotFound || err == WinErrorPathNotFound)
                return false;

            throw RejectOemKey(log, $"Cannot open OEM signing key {oemDisplayPath}: {new Win32Exception(err).Message}");
        }

        if (!WinGetFileInformationByHandle(fileHandle, out var fileInfo))
            throw RejectOemKey(log, $"Cannot inspect OEM signing key {oemDisplayPath}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        if ((fileInfo.FileAttributes & WinFileAttributeReparsePoint) != 0)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: key file is a symbolic link/reparse point");

        if ((fileInfo.FileAttributes & WinFileAttributeDirectory) != 0 || WinGetFileType(fileHandle) != WinFileTypeDisk)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: key file is not a regular file");

        using var dirHandle = WinCreateFile(
            fullInstallDir,
            0,
            WinFileShareRead | WinFileShareWrite | WinFileShareDelete,
            IntPtr.Zero,
            WinOpenExisting,
            WinFileFlagBackupSemantics | WinFileFlagOpenReparsePoint,
            IntPtr.Zero);

        if (dirHandle.IsInvalid)
            throw RejectOemKey(log, $"Cannot open install folder {fullInstallDir} for OEM signing key validation: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        if (!WinGetFileInformationByHandle(dirHandle, out var dirInfo))
            throw RejectOemKey(log, $"Cannot inspect install folder {fullInstallDir} for OEM signing key validation: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        if ((dirInfo.FileAttributes & WinFileAttributeReparsePoint) != 0)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: install folder is a symbolic link/reparse point");

        if ((dirInfo.FileAttributes & WinFileAttributeDirectory) == 0)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: install folder is not a directory");

        var dirFinal = GetWindowsFinalPath(log, dirHandle, fullInstallDir);
        var fileFinal = GetWindowsFinalPath(log, fileHandle, oemDisplayPath);
        var fileParent = Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(fileFinal) ?? "");
        if (!string.Equals(fileParent, Path.TrimEndingDirectorySeparator(dirFinal), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(fileFinal), OemKeyFilename, StringComparison.OrdinalIgnoreCase))
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: resolved path does not match the validated install folder");

        oemText = ReadAllTextFromHandle(fileHandle);
        oemPath = oemDisplayPath;
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static string GetWindowsFinalPath(HelperLog log, SafeFileHandle handle, string displayPath)
    {
        var buffer = new char[512];
        var len = WinGetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, WinVolumeNameNt);
        if (len == 0)
            throw RejectOemKey(log, $"Cannot resolve path for {displayPath}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");

        if (len >= buffer.Length)
        {
            buffer = new char[len];
            len = WinGetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, WinVolumeNameNt);
            if (len == 0 || len >= buffer.Length)
                throw RejectOemKey(log, $"Cannot resolve path for {displayPath}: {new Win32Exception(Marshal.GetLastPInvokeError()).Message}");
        }

        return new string(buffer, 0, (int)len);
    }

    private static bool TryReadValidatedOemKeyTextUnix(HelperLog log, string fullInstallDir, string oemDisplayPath, string? packageTypeId, out string oemPath, out string? oemText)
    {
        oemPath = "";
        oemText = null;

        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            if (File.Exists(oemDisplayPath)
                || Directory.Exists(oemDisplayPath)
                || new FileInfo(oemDisplayPath).LinkTarget != null)
                throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: OEM key ownership validation is not supported on this platform");
            return false;
        }

        var dirFlags = UnixOpenReadOnly | GetUnixDirectoryFlag() | GetUnixNoFollowFlag() | GetUnixCloexecFlag();
        var dirFd = UnixOpen(fullInstallDir, dirFlags);
        if (dirFd < 0)
        {
            var err = Marshal.GetLastPInvokeError();
            if (err == UnixEnoent)
                return false;

            if (err == UnixEloop || err == UnixEnotdir)
            {
                if (TryGetUnixPathStatus(fullInstallDir, out var dirLinkStatus, out var dirProbeErr))
                {
                    var mode = dirLinkStatus.Mode & UnixIfmtMask;
                    if (mode == UnixIfLnk || mode == UnixIfDir)
                    {
                        if (!TryGetUnixPathStatus(oemDisplayPath, out _, out var probeErr)
                            && (probeErr == UnixEnoent || probeErr == UnixEnotdir))
                            return false;

                        var reason = mode == UnixIfLnk
                            ? "install folder is a symbolic link"
                            : "install folder changed during validation";
                        throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: {reason}");
                    }

                    // fullInstallDir is a regular file (or other non-directory), not a symlink
                    return false;
                }

                if (dirProbeErr == UnixEnoent || dirProbeErr == UnixEnotdir)
                    return false;

                if (dirProbeErr == UnixEloop)
                    throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: install folder is a symbolic link");

                throw RejectOemKey(log, $"Cannot inspect install folder {fullInstallDir} for OEM signing key validation: {GetUnixErrorMessage(dirProbeErr)}");
            }

            if (err == UnixEacces && !TryGetUnixPathStatus(oemDisplayPath, out _, out var accessProbeErr) && (accessProbeErr == UnixEnoent || accessProbeErr == UnixEnotdir))
                return false;

            throw RejectOemKey(log, $"Cannot open install folder {fullInstallDir} for OEM signing key validation: {GetUnixErrorMessage(err)}");
        }

        using var dirHandle = new SafeFileHandle((nint)dirFd, ownsHandle: true);
        var fileFlags = UnixOpenReadOnly | GetUnixNoFollowFlag() | GetUnixNonBlockFlag() | GetUnixCloexecFlag();
        var fileFd = OpenAtHandle(dirHandle, OemKeyFilename, fileFlags, out var fileErr);
        if (fileFd < 0)
        {
            if (fileErr == UnixEnoent)
                return false;

            if (fileErr == UnixEloop)
                throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: key file is a symbolic link");

            throw RejectOemKey(log, $"Cannot open OEM signing key {oemDisplayPath}: {GetUnixErrorMessage(fileErr)}");
        }

        using var fileHandle = new SafeFileHandle((nint)fileFd, ownsHandle: true);
        var dirStatus = GetUnixHandleStatusOrThrow(log, dirHandle, oemDisplayPath, "install folder");
        var fileStatus = GetUnixHandleStatusOrThrow(log, fileHandle, oemDisplayPath, "key file");

        if ((dirStatus.Mode & UnixIfmtMask) != UnixIfDir)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: install folder is not a directory");

        if ((fileStatus.Mode & UnixIfmtMask) != UnixIfReg)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: key file is not a regular file");

        var requireRoot = IsSystemPackageType(packageTypeId) || ProcessInfo.IsPrivileged();
        var unsafeWriteMask = requireRoot ? (UnixModeGroupWrite | UnixModeOtherWrite) : UnixModeOtherWrite;

        if ((dirStatus.Mode & unsafeWriteMask) != 0 || (fileStatus.Mode & unsafeWriteMask) != 0)
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: insecure write permissions (dir mode {FormatUnixPermissions(dirStatus.Mode)}, key mode {FormatUnixPermissions(fileStatus.Mode)})");

        var currentUid = ProcessInfo.UnixUserId();
        if (!IsTrustedUnixOwner(dirStatus.Uid, currentUid, requireRoot) || !IsTrustedUnixOwner(fileStatus.Uid, currentUid, requireRoot))
        {
            var reason = requireRoot
                ? $"root (uid 0) ownership is required (dir uid={dirStatus.Uid}, key uid={fileStatus.Uid})"
                : $"untrusted owner (dir uid={dirStatus.Uid}, key uid={fileStatus.Uid}, expected root or uid {currentUid})";
            throw RejectOemKey(log, $"Refusing OEM signing key {oemDisplayPath}: {reason}");
        }

        oemText = ReadAllTextFromHandle(fileHandle);
        oemPath = oemDisplayPath;
        return true;
    }

    private static string ReadAllTextFromHandle(SafeFileHandle handle)
    {
        using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static InvalidOperationException RejectOemKey(HelperLog log, string message)
    {
        log.Write(message);
        return new InvalidOperationException(message);
    }

    private static UnixFileStatus GetUnixHandleStatusOrThrow(HelperLog log, SafeFileHandle handle, string oemDisplayPath, string subject)
    {
        if (!TryGetUnixHandleStatus(handle, out var status, out var errno))
            throw RejectOemKey(log, $"Cannot inspect {subject} for OEM signing key {oemDisplayPath}: {GetUnixErrorMessage(errno)}");
        return status;
    }

    private static int OpenAtHandle(SafeFileHandle dirHandle, string relativeName, int flags, out int errno)
    {
        var addedRef = false;
        dirHandle.DangerousAddRef(ref addedRef);
        try
        {
            var fd = UnixOpenAt((int)dirHandle.DangerousGetHandle(), relativeName, flags);
            errno = fd < 0 ? Marshal.GetLastPInvokeError() : 0;
            return fd;
        }
        finally
        {
            if (addedRef)
                dirHandle.DangerousRelease();
        }
    }

    private static bool TryGetUnixHandleStatus(SafeFileHandle handle, out UnixFileStatus status, out int errno)
    {
        var addedRef = false;
        handle.DangerousAddRef(ref addedRef);
        try
        {
            var fd = (int)handle.DangerousGetHandle();
            if (OperatingSystem.IsMacOS())
                return TryGetMacOSStatus(fd, null, out status, out errno);
            if (OperatingSystem.IsLinux())
                return TryGetLinuxStatus(fd, null, out status, out errno);
        }
        finally
        {
            if (addedRef)
                handle.DangerousRelease();
        }

        status = default;
        errno = UnixEnosys;
        return false;
    }

    private static bool TryGetUnixPathStatus(string path, out UnixFileStatus status, out int errno)
    {
        if (OperatingSystem.IsMacOS())
            return TryGetMacOSStatus(null, path, out status, out errno);
        if (OperatingSystem.IsLinux())
            return TryGetLinuxStatus(null, path, out status, out errno);

        status = default;
        errno = UnixEnosys;
        return false;
    }

    [SupportedOSPlatform("macos")]
    private static bool TryGetMacOSStatus(int? fd, string? path, out UnixFileStatus status, out int errno)
    {
        var useInode64 = RuntimeInformation.ProcessArchitecture is Architecture.X86 or Architecture.X64;
        MacOSStat buf;
        int rc;
        if (fd.HasValue)
            rc = useInode64 ? MacOSFstatInode64(fd.Value, out buf) : MacOSFstatNative(fd.Value, out buf);
        else
            rc = useInode64 ? MacOSLstatInode64(path!, out buf) : MacOSLstatNative(path!, out buf);

        return TryBuildUnixStatus(rc, buf.st_mode, buf.st_uid, out status, out errno);
    }

    [SupportedOSPlatform("linux")]
    private static bool TryGetLinuxStatus(int? fd, string? path, out UnixFileStatus status, out int errno)
    {
        try
        {
            var dirfd = fd ?? -100;
            var target = fd.HasValue ? "" : path!;
            var flags = fd.HasValue ? LinuxAtEmptyPath : LinuxAtSymlinkNofollow;
            const uint requiredMask = LinuxStatxType | LinuxStatxMode | LinuxStatxUid;

            if (LinuxStatxCall(dirfd, target, flags, requiredMask, out var stx) == 0)
            {
                if ((stx.stx_mask & requiredMask) == requiredMask)
                    return TryBuildUnixStatus(0, stx.stx_mode, stx.stx_uid, out status, out errno);
            }
            else
            {
                errno = Marshal.GetLastPInvokeError();
                if (errno != UnixEnosysLinux && errno != UnixEperm)
                {
                    status = default;
                    return false;
                }
            }
        }
        catch (EntryPointNotFoundException)
        {
        }

        if (RuntimeInformation.ProcessArchitecture == Architecture.X64)
        {
            LinuxStatX64 buf;
            int rc;
            if (fd.HasValue)
            {
                try { rc = LinuxFstatX64(fd.Value, out buf); }
                catch (EntryPointNotFoundException) { rc = LinuxFxstatX64(1, fd.Value, out buf); }
            }
            else
            {
                try { rc = LinuxLstatX64(path!, out buf); }
                catch (EntryPointNotFoundException) { rc = LinuxLxstatX64(1, path!, out buf); }
            }
            return TryBuildUnixStatus(rc, buf.st_mode, buf.st_uid, out status, out errno);
        }

        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            LinuxStatArm64 buf;
            int rc;
            if (fd.HasValue)
            {
                try { rc = LinuxFstatArm64(fd.Value, out buf); }
                catch (EntryPointNotFoundException) { rc = LinuxFxstatArm64(0, fd.Value, out buf); }
            }
            else
            {
                try { rc = LinuxLstatArm64(path!, out buf); }
                catch (EntryPointNotFoundException) { rc = LinuxLxstatArm64(0, path!, out buf); }
            }
            return TryBuildUnixStatus(rc, buf.st_mode, buf.st_uid, out status, out errno);
        }

        status = default;
        errno = UnixEnosys;
        return false;
    }

    private static bool TryBuildUnixStatus(int rc, uint mode, uint rawUid, out UnixFileStatus status, out int errno)
    {
        if (rc == 0 && rawUid <= int.MaxValue)
        {
            status = new UnixFileStatus(mode, (int)rawUid);
            errno = 0;
            return true;
        }

        errno = rc == 0 ? UnixEperm : Marshal.GetLastPInvokeError();
        status = default;
        return false;
    }

    private static int GetUnixDirectoryFlag()
    {
        if (OperatingSystem.IsMacOS())
            return 0x100000;

        return RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
            ? 0x4000
            : 0x10000;
    }

    private static int GetUnixNoFollowFlag()
    {
        if (OperatingSystem.IsMacOS())
            return 0x0100;

        return RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64
            ? 0x8000
            : 0x20000;
    }

    private static int GetUnixNonBlockFlag()
        => OperatingSystem.IsMacOS() ? 0x0004 : 0x0800;

    private static int GetUnixCloexecFlag()
        => OperatingSystem.IsMacOS() ? 0x1000000 : 0x80000;

    private static string FormatUnixPermissions(uint mode)
        => Convert.ToString(mode & 0xFFFu, 8).PadLeft(3, '0');

    private static string GetUnixErrorMessage(int errno)
        => Marshal.GetPInvokeErrorMessage(errno);

    /// <summary>
    /// Parses keys from text, one RSAKeyValue XML string per line; the whole text is also tried as one key
    /// </summary>
    /// <param name="text">The text</param>
    /// <returns>The keys found</returns>
    public static IReadOnlyList<RsaPublicKey> Parse(string? text)
    {
        var keys = new List<RsaPublicKey>();
        if (string.IsNullOrWhiteSpace(text))
            return keys;

        var candidates = new List<string> { text.Trim() };
        candidates.AddRange(text.Split(['\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        foreach (var c in candidates)
        {
            var key = RsaPublicKey.ParseXml(c);
            if (key != null && !keys.Exists(k => k.Matches(key)))
                keys.Add(key);
        }

        return keys;
    }

    private static string? ReadEmbedded()
    {
        try
        {
            using var rs = typeof(TrustedKeys).Assembly.GetManifestResourceStream(EmbeddedResourceName);
            if (rs == null)
                return null;
            using var rd = new StreamReader(rs);
            return rd.ReadToEnd();
        }
        catch
        {
            return null;
        }
    }
}
