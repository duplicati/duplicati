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
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage.Disk;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Vanara.PInvoke;
using static Vanara.PInvoke.Kernel32;

[assembly: InternalsVisibleTo("Duplicati.UnitTest")]

namespace Duplicati.Library.SourceProvider.DiskImage.Disk;

/// <summary>
/// A wrapper around a raw disk that redirects reads to VSS snapshot devices for snapshotted volumes.
/// This ensures that data read from snapshotted volumes is crash-consistent, while data outside
/// snapshotted volumes (partition table, unallocated space) is read from the raw disk.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class VssDiskWrapper : IRawDisk
{
    private static readonly string LOGTAG = Duplicati.Library.Logging.Log.LogTagFromType<VssDiskWrapper>();

    /// <summary>
    /// The underlying raw disk.
    /// </summary>
    private readonly IRawDisk _rawDisk;

    internal interface ISnapshotHandle : IDisposable
    {
        bool Seek(long offset);
        bool Read(IntPtr buffer, uint length, out uint bytesRead);
        int GetLastError();
    }

    private sealed class Win32SnapshotHandle(SafeHFILE handle) : ISnapshotHandle
    {
        public bool Seek(long offset)
            => SetFilePointerEx(handle, offset, out _, SeekOrigin.Begin);

        public bool Read(IntPtr buffer, uint length, out uint bytesRead)
            => ReadFile(handle, buffer, length, out bytesRead, IntPtr.Zero);

        public int GetLastError()
            => Marshal.GetLastWin32Error();

        public void Dispose()
            => handle.Dispose();
    }

    private sealed class SnapshotVolume(long startOffset, long endOffset, ISnapshotHandle handle)
    {
        public long StartOffset { get; } = startOffset;
        public long EndOffset { get; } = endOffset;
        public ISnapshotHandle Handle { get; } = handle;
        public SemaphoreSlim IoLock { get; } = new(1, 1);
    }

    /// <summary>
    /// Mapping from partition offset ranges to snapshot device handles.
    /// </summary>
    private readonly List<SnapshotVolume> _snapshotVolumes = [];

    /// <summary>
    /// How long <see cref="Dispose"/> waits for a read that is still running on a snapshot volume.
    /// </summary>
    private static readonly TimeSpan DisposeIoWaitTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Configured per-volume I/O wait timeout used during disposal (overridable in unit tests).
    /// </summary>
    private readonly TimeSpan _disposeIoWaitTimeout = DisposeIoWaitTimeout;

    /// <summary>
    /// Indicates whether the wrapper has been disposed (0 = active, 1 = disposed).
    /// </summary>
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="VssDiskWrapper"/> class.
    /// </summary>
    /// <param name="rawDisk">The raw disk to wrap.</param>
    private VssDiskWrapper(IRawDisk rawDisk)
    {
        _rawDisk = rawDisk ?? throw new ArgumentNullException(nameof(rawDisk));
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="VssDiskWrapper"/> class with pre-opened snapshot handles for testing.
    /// </summary>
    internal VssDiskWrapper(
        IRawDisk rawDisk,
        IEnumerable<(long StartOffset, long EndOffset, ISnapshotHandle Handle)> snapshotVolumes,
        TimeSpan? disposeIoWaitTimeout = null)
        : this(rawDisk)
    {
        _disposeIoWaitTimeout = disposeIoWaitTimeout ?? DisposeIoWaitTimeout;
        foreach (var (startOffset, endOffset, handle) in snapshotVolumes)
            _snapshotVolumes.Add(new SnapshotVolume(startOffset, endOffset, handle));
    }

    /// <summary>
    /// Gets the disk without the snapshots, which shows the data as it is stored.
    /// </summary>
    internal IRawDisk UnderlyingDisk => _rawDisk;

    /// <inheritdoc />
    public static string Prefix => Windows.Prefix;

    /// <inheritdoc />
    public string DevicePath => _rawDisk.DevicePath;

    /// <inheritdoc />
    public long Size => _rawDisk.Size;

    /// <inheritdoc />
    public int SectorSize => _rawDisk.SectorSize;

    /// <inheritdoc />
    public long Sectors => _rawDisk.Sectors;

    /// <inheritdoc />
    public bool IsWriteable => false; // VSS snapshots are read-only

    /// <summary>
    /// Creates a new VSS disk wrapper for the specified disk.
    /// </summary>
    /// <param name="rawDisk">The raw disk to wrap.</param>
    /// <param name="snapshotService">The snapshot service that provides snapshot device paths.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A new VSS disk wrapper, or null if VSS is not available or no volumes were found.</returns>
    public static async Task<VssDiskWrapper?> CreateAsync(IRawDisk rawDisk, ISnapshotService snapshotService, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return null;

        // Get the volumes on this disk
        var volumes = await GetVolumesOnDiskAsync(rawDisk.DevicePath, cancellationToken).ConfigureAwait(false);
        if (volumes.Count == 0)
        {
            Duplicati.Library.Logging.Log.WriteInformationMessage(LOGTAG, "NoVolumesFound", "No volumes found on disk {0}, skipping VSS", rawDisk.DevicePath);
            return null;
        }

        Duplicati.Library.Logging.Log.WriteInformationMessage(LOGTAG, "CreatingVssSnapshot", "Creating VSS disk wrapper for disk {0} with volumes: {1}", rawDisk.DevicePath, string.Join(", ", volumes.Select(v => v.DriveLetter)));

        var wrapper = new VssDiskWrapper(rawDisk);
        var openedAny = false;

        foreach (var volume in volumes)
        {
            var driveLetter = volume.DriveLetter + ":\\";
            string snapshotPath;
            try
            {
                snapshotPath = snapshotService.ConvertToSnapshotPath(driveLetter);
            }
            catch (Exception ex)
            {
                Duplicati.Library.Logging.Log.WriteVerboseMessage(LOGTAG, "SnapshotPathFailed", ex, "Failed to get snapshot path for volume {0}", driveLetter);
                continue;
            }

            // Check if the snapshot path is a real VSS snapshot device
            if (!snapshotPath.Contains("HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase))
            {
                Duplicati.Library.Logging.Log.WriteVerboseMessage(LOGTAG, "NoSnapshotForVolume", "No VSS snapshot available for volume {0}", driveLetter);
                continue;
            }

            // Remove the trailing backslash to get the device path
            var devicePath = snapshotPath.TrimEnd('\\');

            var handle = CreateFile(
                devicePath,
                Kernel32.FileAccess.GENERIC_READ,
                FILE_SHARE.FILE_SHARE_READ | FILE_SHARE.FILE_SHARE_WRITE,
                null,
                CreationOption.OPEN_EXISTING,
                FileFlagsAndAttributes.FILE_FLAG_NO_BUFFERING,
                IntPtr.Zero);

            if (handle.IsInvalid)
            {
                var error = System.Runtime.InteropServices.Marshal.GetLastWin32Error();
                Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "SnapshotOpenFailed", null, "Failed to open snapshot device {0}: Win32 Error Code {1}", devicePath, error);
                continue;
            }

            wrapper._snapshotVolumes.Add(new SnapshotVolume(volume.Offset, volume.Offset + volume.Size, new Win32SnapshotHandle(handle)));
            openedAny = true;
            Duplicati.Library.Logging.Log.WriteVerboseMessage(LOGTAG, "SnapshotOpened", "Opened snapshot device {0} for partition at offset {1}", devicePath, volume.Offset);
        }

        if (!openedAny)
        {
            Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "NoSnapshotsOpened", null, "Failed to open any snapshot devices, falling back to raw disk");
            return null;
        }

        return wrapper;
    }

    /// <inheritdoc />
    public Task<string?> InitializeAsync(CancellationToken cancellationToken)
        => Task.FromResult<string?>(null); // Already initialized via CreateAsync

    /// <inheritdoc />
    public Task<string?> InitializeAsync(bool enableWrite, CancellationToken cancellationToken)
        => Task.FromResult<string?>(enableWrite ? "VSS snapshots are read-only" : null);

    /// <inheritdoc />
    public Task<bool> AutoUnmountAsync(CancellationToken cancellationToken)
        => _rawDisk.AutoUnmountAsync(cancellationToken);

    /// <inheritdoc />
    public Task<bool> FinalizeAsync(CancellationToken cancellationToken)
    {
        Dispose();
        return Task.FromResult(true);
    }

    /// <inheritdoc />
    public async Task<Stream> ReadSectorsAsync(long startSector, int sectorCount, CancellationToken cancellationToken)
    {
        long offset = startSector * SectorSize;
        int length = sectorCount * SectorSize;
        return await ReadBytesAsync(offset, length, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Stream> ReadBytesAsync(long offset, int length, CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var bytesRead = await ReadBytesAsync(offset, buffer, cancellationToken).ConfigureAwait(false);
        return new MemoryStream(buffer, 0, bytesRead);
    }

    /// <inheritdoc />
    public async Task<int> ReadBytesAsync(long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        if (destination.Length == 0)
            return 0;

        if (offset < 0 || offset + destination.Length > Size)
            throw new InvalidOperationException($"The requested read would read beyond disk size: {offset} + {destination.Length} > {Size}");

        // Find the snapshot volume that contains this offset
        foreach (var volume in _snapshotVolumes)
        {
            if (offset >= volume.StartOffset && offset < volume.EndOffset)
            {
                // Calculate how much we can read from this snapshot
                var bytesAvailable = (int)Math.Min(destination.Length, volume.EndOffset - offset);
                var snapshotOffset = offset - volume.StartOffset;

                // Read from the snapshot device
                var bytesRead = await ReadFromSnapshotAsync(volume, snapshotOffset, destination.Slice(0, bytesAvailable), cancellationToken).ConfigureAwait(false);

                // If we read everything requested, we're done
                if (bytesRead >= destination.Length)
                    return bytesRead;

                // If there's more to read, continue reading from the raw disk for the remainder
                if (bytesRead < destination.Length)
                {
                    var remainingBytes = await _rawDisk.ReadBytesAsync(offset + bytesRead, destination.Slice(bytesRead), cancellationToken).ConfigureAwait(false);
                    return bytesRead + remainingBytes;
                }

                return bytesRead;
            }
        }

        // Not in a snapshotted volume, read from the raw disk
        return await _rawDisk.ReadBytesAsync(offset, destination, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Reads data from a snapshot device handle.
    /// </summary>
    /// <param name="volume">The snapshot volume containing the device handle and I/O lock.</param>
    /// <param name="offset">The offset within the snapshot to read from.</param>
    /// <param name="destination">The buffer to read into.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The number of bytes read.</returns>
    private async Task<int> ReadFromSnapshotAsync(SnapshotVolume volume, long offset, Memory<byte> destination, CancellationToken cancellationToken)
    {
        if (destination.Length == 0)
            return 0;

        // Calculate aligned offset and length for unbuffered I/O (FILE_FLAG_NO_BUFFERING)
        var sectorSize = SectorSize > 0 ? SectorSize : 512;
        long alignedOffset = (offset / sectorSize) * sectorSize;
        long offsetDelta = offset - alignedOffset;
        long alignedLength = ((offsetDelta + destination.Length + sectorSize - 1) / sectorSize) * sectorSize;
        if (alignedLength > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(destination), $"Aligned read length {alignedLength} exceeds maximum Win32 ReadFile transfer size.");

        var alignment = BitOperations.IsPow2((uint)sectorSize) ? (nuint)sectorSize : 4096u;

        await volume.IoLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            return await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();

                unsafe
                {
                    var alignedBuffer = (byte*)NativeMemory.AlignedAlloc((nuint)alignedLength, alignment);
                    try
                    {
                        var seeked = volume.Handle.Seek(alignedOffset);
                        if (!seeked)
                        {
                            var error = volume.Handle.GetLastError();
                            throw new IOException($"Failed to seek to offset {alignedOffset} in snapshot. Win32 Error Code: {error}");
                        }

                        var result = volume.Handle.Read((IntPtr)alignedBuffer, (uint)alignedLength, out uint bytesRead);
                        if (!result)
                        {
                            var error = volume.Handle.GetLastError();
                            throw new IOException($"Failed to read from snapshot at offset {alignedOffset}. Win32 Error Code: {error}");
                        }

                        long availableAfterDelta = (long)bytesRead - offsetDelta;
                        int bytesToCopy = availableAfterDelta > 0
                            ? (int)Math.Min(destination.Length, availableAfterDelta)
                            : 0;
                        if (bytesToCopy > 0)
                            new ReadOnlySpan<byte>(alignedBuffer + offsetDelta, bytesToCopy).CopyTo(destination.Span);

                        return bytesToCopy;
                    }
                    finally
                    {
                        NativeMemory.AlignedFree(alignedBuffer);
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            volume.IoLock.Release();
        }
    }

    /// <inheritdoc />
    public Task<int> WriteSectorsAsync(long startSector, byte[] data, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Write operations are not supported on VSS snapshots.");

    /// <inheritdoc />
    public Task<int> WriteBytesAsync(long offset, byte[] data, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Write operations are not supported on VSS snapshots.");

    /// <inheritdoc />
    public Task<int> WriteBytesAsync(long offset, ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
        => throw new InvalidOperationException("Write operations are not supported on VSS snapshots.");

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        foreach (var volume in _snapshotVolumes)
        {
            // A read that is still running uses the snapshot handle, so wait up to
            // DisposeIoWaitTimeout for it to finish rather than hanging Dispose indefinitely.
            var idle = volume.IoLock.Wait(_disposeIoWaitTimeout);
            try
            {
                volume.Handle?.Dispose();
            }
            catch
            {
                // Ignore disposal errors
            }
            finally
            {
                // The lock is not disposed, so any read waiting for it wakes up and exits
                // on the disposed wrapper instead of hanging.
                if (idle)
                    volume.IoLock.Release();
            }
        }

        _rawDisk?.Dispose();
    }

    /// <inheritdoc />
    public static IAsyncEnumerable<PhysicalDriveInfo> ListPhysicalDrivesAsync(CancellationToken cancellationToken)
        => Windows.ListPhysicalDrivesAsync(cancellationToken);

    /// <summary>
    /// Reads the disk number off a device path, e.g. "\\.\PhysicalDrive0" gives 0.
    /// </summary>
    /// <param name="devicePath">The disk device path.</param>
    /// <param name="diskNumber">The disk number, when the path carries one.</param>
    /// <returns>True when the path ends in a disk number.</returns>
    internal static bool TryGetDiskNumber(string devicePath, out int diskNumber)
    {
        var trimmed = (devicePath ?? string.Empty).TrimEnd('\\', '/');
        var start = trimmed.Length;
        while (start > 0 && char.IsAsciiDigit(trimmed[start - 1]))
            start--;

        diskNumber = 0;
        return start < trimmed.Length && int.TryParse(trimmed.AsSpan(start), out diskNumber);
    }

    /// <summary>
    /// Gets the volumes on the specified disk.
    /// </summary>
    /// <param name="devicePath">The disk device path (e.g., "\\.\PhysicalDrive0").</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A list of volumes on the disk with their offsets and sizes.</returns>
    internal static async Task<List<VolumeInfo>> GetVolumesOnDiskAsync(string devicePath, CancellationToken cancellationToken)
    {
        if (!TryGetDiskNumber(devicePath, out var diskNumber))
            return [];

        var script = $@"
Get-CimInstance -ClassName MSFT_Partition -Namespace Root/Microsoft/Windows/Storage -Filter 'DiskNumber={diskNumber}' |
Where-Object {{ $_.DriveLetter -ne $null -and $_.DriveLetter -ne [char]0 -and $_.DriveLetter -ne '' }} |
ForEach-Object {{
    [pscustomobject]@{{
        DriveLetter = $_.DriveLetter.ToString()
        Offset      = [long]$_.Offset
        Size        = [long]$_.Size
    }}
}} | ConvertTo-Json -Depth 4
";

        var output = await Windows.RunPowerShellAsync(script, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(output))
            return [];

        try
        {
            using var doc = JsonDocument.Parse(output);
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                var volumes = JsonSerializer.Deserialize<VolumeInfo[]>(output);
                return volumes?.ToList() ?? [];
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                var volume = JsonSerializer.Deserialize<VolumeInfo>(output);
                return volume != null ? [volume] : [];
            }
        }
        catch (JsonException ex)
        {
            Duplicati.Library.Logging.Log.WriteWarningMessage(LOGTAG, "FailedVolumeParsing", ex, "Failed to parse volume output");
        }

        return [];
    }

    /// <summary>
    /// Information about a volume on a disk.
    /// </summary>
    internal sealed class VolumeInfo
    {
        public string DriveLetter { get; set; } = "";
        public long Offset { get; set; }
        public long Size { get; set; }
    }
}
