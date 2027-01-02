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
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Duplicati.Library.SourceProvider.DiskImage.Disk;

/// <summary>
/// The Windows API calls used to read and write disk devices
/// </summary>
[SupportedOSPlatform("windows")]
internal static partial class WindowsNative
{
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_FLAG_NO_BUFFERING = 0x20000000;

    private const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;
    private const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
    private const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;

    /// <summary>
    /// The DISK_GEOMETRY_EX structure, with the space for the first byte of the data after it
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct DiskGeometryEx
    {
        public long Cylinders;
        public int MediaType;
        public uint TracksPerCylinder;
        public uint SectorsPerTrack;
        public uint BytesPerSector;
        public long DiskSize;
        public byte Data;
    }

    /// <summary>
    /// Opens a device for unbuffered access, shared with other programs that read and write it
    /// </summary>
    /// <param name="path">The path of the device</param>
    /// <param name="enableWrite">True to open it for writing as well</param>
    /// <returns>The handle, which is invalid if the device could not be opened</returns>
    public static SafeFileHandle OpenDevice(string path, bool enableWrite)
        => CreateFile(path, enableWrite ? GENERIC_READ | GENERIC_WRITE : GENERIC_READ, FileShare.ReadWrite, IntPtr.Zero, FileMode.Open, FILE_FLAG_NO_BUFFERING, IntPtr.Zero);

    /// <summary>
    /// Allows reading and writing past the end of the file system on a volume
    /// </summary>
    /// <param name="device">The handle of the device</param>
    public static unsafe void AllowExtendedAccess(SafeFileHandle device)
        => DeviceIoControl(device, FSCTL_ALLOW_EXTENDED_DASD_IO, null, 0, null, 0, out _, IntPtr.Zero);

    /// <summary>
    /// Gets the size of a sector
    /// </summary>
    /// <param name="device">The handle of the device</param>
    /// <param name="sectorSize">The size in bytes</param>
    /// <returns>True if the device gave its geometry. If not, the last error says why</returns>
    public static unsafe bool TryGetSectorSize(SafeFileHandle device, out uint sectorSize)
    {
        DiskGeometryEx geometry = default;
        var result = DeviceIoControl(device, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, &geometry, (uint)sizeof(DiskGeometryEx), out _, IntPtr.Zero);
        sectorSize = geometry.BytesPerSector;
        return result;
    }

    /// <summary>
    /// Gets the size of a device
    /// </summary>
    /// <param name="device">The handle of the device</param>
    /// <param name="length">The size in bytes</param>
    /// <returns>True if the device gave its size. If not, the last error says why</returns>
    public static unsafe bool TryGetLength(SafeFileHandle device, out long length)
    {
        long value = 0;
        var result = DeviceIoControl(device, IOCTL_DISK_GET_LENGTH_INFO, null, 0, &value, sizeof(long), out _, IntPtr.Zero);
        length = value;
        return result;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial SafeFileHandle CreateFile(string fileName, uint desiredAccess, FileShare shareMode, IntPtr securityAttributes, FileMode creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool DeviceIoControl(SafeFileHandle device, uint controlCode, void* input, uint inputSize, void* output, uint outputSize, out uint bytesReturned, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetFilePointerEx(SafeFileHandle file, long distance, out long newPosition, SeekOrigin origin);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool ReadFile(SafeFileHandle file, IntPtr buffer, uint bytesToRead, out uint bytesRead, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool WriteFile(SafeFileHandle file, IntPtr buffer, uint bytesToWrite, out uint bytesWritten, IntPtr overlapped);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FlushFileBuffers(SafeFileHandle file);
}

/// <summary>
/// Memory from the global heap, freed when it is disposed or no longer used
/// </summary>
internal sealed class NativeBuffer : SafeHandleZeroOrMinusOneIsInvalid
{
    /// <summary>
    /// Allocates the memory
    /// </summary>
    /// <param name="size">The size in bytes</param>
    public NativeBuffer(int size)
        : base(ownsHandle: true)
        => SetHandle(Marshal.AllocHGlobal(size));

    /// <inheritdoc />
    protected override bool ReleaseHandle()
    {
        Marshal.FreeHGlobal(handle);
        return true;
    }
}
