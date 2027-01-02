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

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ext;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Fat32;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Lvm;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Ntfs;
using Duplicati.Library.SourceProvider.DiskImage.Filesystem.Xfs;
using Duplicati.Library.SourceProvider.DiskImage.General;
using Duplicati.Library.SourceProvider.DiskImage.Partition;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V2.Backup;

/// <summary>Read-only browsing of individual files inside the NTFS, FAT32, ext2, ext3, ext4 and XFS partitions of disk image backups, including the logical partitions of MBR disks, and the ext2, ext3, ext4 and XFS logical volumes of LVM.</summary>
public sealed class DiskImageBrowse : IEndpointV2
{
    /// <summary>
    /// Matches a block of a partition whose file system can be browsed, such as ".../part_GPT_1/fs_NTFS/0000000000000000".
    /// </summary>
    private static readonly Regex BrowsableBlock = new(@"^(?<folder>.*/)fs_(?<fs>NTFS|FAT32|Ext[234])/(?<offset>[0-9A-Fa-f]{16})$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    /// <summary>
    /// Matches the first block of a partition without a known file system, which can be an extended partition, an LVM physical volume or XFS.
    /// </summary>
    private static readonly Regex RawBlock = new(@"^(?<folder>.*/part_[A-Za-z]+_[0-9]+/)fs_Unknown/0{16}$", RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private const string PartitionNameMetadata = "diskimage:Name";
    private static readonly string LOGTAG = Library.Logging.Log.LogTagFromType<DiskImageBrowse>();
    private const int MaxPageSize = 500;
    private const int MaxPartitionMetadataSize = 64 * 1024;
    private const long MaxDownloadSize = 1024L * 1024 * 1024;

    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/backup/disk-image/partitions", async ([FromServices] Connection db, [FromServices] IQueueRunnerService queue,
            [FromBody] DiskImageSnapshotRequestDto input, CancellationToken ct) =>
            ResponseEnvelope.Result((await LoadCatalogAsync(db, queue, input, ct).ConfigureAwait(false)).Partitions
                .Select(p => new DiskImagePartitionDto(p.Id, p.Label)).ToArray())).RequireAuthorization();

        group.MapPost("/backup/disk-image/folders", async ([FromServices] Connection db, [FromServices] IQueueRunnerService queue,
            [FromBody] DiskImageFolderRequestDto input, CancellationToken ct) =>
        {
            if (input.Page < 0 || input.PageSize is < 1 or > MaxPageSize || input.Page > int.MaxValue / input.PageSize || input.FolderRecord < 0)
                throw new BadRequestException("Invalid folder or page.");
            var (entries, wasInUse) = await ListFolderAsync(db, queue, input, ct).ConfigureAwait(false);
            return new DiskImageFolderResponseDto
            {
                Success = true,
                Error = null,
                StatusCode = "OK",
                Data = entries.Skip(input.Page * input.PageSize).Take(input.PageSize)
                    .Select(e => new DiskImageEntryDto(e.RecordNumber, e.ParentRecord, e.Name, e.IsDirectory, e.Size, e.LastModified)).ToArray(),
                PageInfo = new PageInfo
                {
                    Total = entries.Count,
                    Page = input.Page,
                    Pages = (entries.Count + input.PageSize - 1) / input.PageSize,
                    PageSize = input.PageSize
                },
                WasInUse = wasInUse
            };
        }).RequireAuthorization();

        group.MapPost("/backup/disk-image/files/download", async ([FromServices] Connection db, [FromServices] IQueueRunnerService queue,
            [FromBody] DiskImageFileRequestDto input, HttpContext context, CancellationToken ct) =>
        {
            if (db.ApplicationSettings.DisableRestoreDownload)
                throw new ForbiddenException("Downloading restored files is disabled on this server.");
            if (input.ParentRecord < 0 || input.FileRecord < 0 || string.IsNullOrEmpty(input.Name) || input.Name.Length > 255)
                throw new BadRequestException("Invalid file entry.");

            var opened = await LockPartitionAsync(db, queue, input, input.PartitionId, ct).ConfigureAwait(false);
            try
            {
                var browser = opened.Browser;
                IReadOnlyList<ImageBrowseEntry> entries;
                try
                {
                    entries = await browser.ListFolderAsync(input.ParentRecord, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is NotSupportedException or InvalidDataException)
                {
                    throw new UserInformationException($"The folder of this file cannot be read from the disk image: {ex.Message}", "DiskImageBrowseUnreadableFolder");
                }
                var entry = entries.FirstOrDefault(e => !e.IsDirectory && e.RecordNumber == input.FileRecord && e.Name == input.Name)
                    ?? throw new NotFoundException("File not found in the selected directory.");
                if (entry.Size < 0 || entry.Size > MaxDownloadSize)
                    throw new UserInformationException($"The file is larger than {MaxDownloadSize / (1024 * 1024)} MiB; restore the disk to get it.", "DiskImageBrowseFileTooLarge");
                // Linux allows names such as "dev-disk\x2dlabel.swap", which other systems do not
                var downloadName = string.Concat(entry.Name.Select(c => char.IsControl(c) || c is '/' or '\\' ? '_' : c));

                using var temporary = new Library.Utility.TempFile();
                var stream = new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose
                });
                try
                {
                    await browser.CopyFileAsync(entry.RecordNumber, stream, ct).ConfigureAwait(false);
                    if (stream.Length != entry.Size)
                        throw new ServerErrorException("The restored file size does not match the backup.");
                    stream.Position = 0;
                    context.Response.Headers.CacheControl = "no-store";
                    temporary.Protected = true;
                    return Results.File(stream, "application/octet-stream", downloadName);
                }
                catch (NotSupportedException ex)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw new UserInformationException($"This file cannot be downloaded from the disk image: {ex.Message}", "DiskImageBrowseUnsupportedFile");
                }
                catch (InvalidDataException ex)
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw new UserInformationException($"This file cannot be read from the disk image: {ex.Message}", "DiskImageBrowseDamagedFile");
                }
                catch
                {
                    await stream.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            }
            finally
            {
                opened.Lock.Release();
            }
        }).RequireAuthorization();
    }

    /// <summary>
    /// Lists a folder, or the root folder if none is given.
    /// </summary>
    /// <returns>The entries, and true if the file system was in use during the backup.</returns>
    private static async Task<(IReadOnlyList<ImageBrowseEntry> Entries, bool WasInUse)> ListFolderAsync(Connection db, IQueueRunnerService queue, DiskImageFolderRequestDto input, CancellationToken ct)
    {
        var opened = await GetPartitionAsync(db, queue, input, input.PartitionId, ct).ConfigureAwait(false);
        try
        {
            // Listing does not use the source of the downloads, so it needs no lock. A folder that has to be read
            // from the backup can still wait for a download, as the restores of a backup run one at a time.
            return (await opened.Browser.ListFolderAsync(input.FolderRecord ?? opened.Browser.RootRecord, ct).ConfigureAwait(false), opened.Browser.WasInUse);
        }
        catch (NotSupportedException ex)
        {
            throw new UserInformationException($"This folder cannot be listed: {ex.Message}", "DiskImageBrowseUnsupportedFolder");
        }
        catch (InvalidDataException ex)
        {
            throw new UserInformationException($"This folder cannot be read from the disk image: {ex.Message}", "DiskImageBrowseDamagedFolder");
        }
    }

    /// <summary>
    /// Gets a partition with its lock held, for reading a file from the backup. The block source serves one reader
    /// at a time. A partition that is evicted from the cache meanwhile is loaded again.
    /// </summary>
    private static async Task<OpenedPartition> LockPartitionAsync(Connection db, IQueueRunnerService queue, DiskImageSnapshotRequestDto input, string partitionId, CancellationToken ct)
    {
        while (true)
        {
            var opened = await GetPartitionAsync(db, queue, input, partitionId, ct).ConfigureAwait(false);
            await opened.Lock.WaitAsync(ct).ConfigureAwait(false);
            if (!opened.Closed)
                return opened;
            opened.Lock.Release();
        }
    }

    /// <summary>
    /// A loaded partition. Loading reads the whole MFT or all the FAT folders from the backup, which
    /// takes several restores, so the result is kept for a while to make browsing the folders fast.
    /// </summary>
    private sealed class OpenedPartition(IImageBrowser browser, BackupBlockSource source)
    {
        public IImageBrowser Browser { get; } = browser;
        public BackupBlockSource Source { get; } = source;
        public SemaphoreSlim Lock { get; } = new(1, 1);
        public DateTime LastUsed { get; set; } = DateTime.UtcNow;
        /// <summary>Set, with <see cref="Lock"/> held, when the partition is evicted and its blocks are freed.</summary>
        public bool Closed { get; set; }
    }

    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(15);
    private const int MaxOpenPartitions = 4;
    private static readonly object s_cacheLock = new();
    private static readonly Dictionary<string, (Task<OpenedPartition> Task, DateTime LastUsed)> s_cache = new(StringComparer.Ordinal);

    private static async Task<OpenedPartition> GetPartitionAsync(Connection db, IQueueRunnerService queue, DiskImageSnapshotRequestDto input, string partitionId, CancellationToken ct)
    {
        ValidateSnapshotRequest(input);
        ValidatePartitionId(partitionId);
        // The backup must still exist, also when the partition is cached
        _ = db.GetBackup(input.BackupId) ?? throw new NotFoundException("Backup not found.");
        var key = $"{input.BackupId}|{input.SnapshotTime.ToUnixTimeSeconds()}|{partitionId}";

        Task<OpenedPartition> task;
        lock (s_cacheLock)
        {
            var now = DateTime.UtcNow;
            foreach (var expired in s_cache.Where(x => now - x.Value.LastUsed > CacheLifetime).Select(x => x.Key).ToArray())
                Evict(expired);

            if (s_cache.TryGetValue(key, out var cached))
                task = cached.Task;
            else
            {
                while (s_cache.Count >= MaxOpenPartitions)
                    Evict(s_cache.MinBy(x => x.Value.LastUsed).Key);
                // Not bound to this request, so a closed browser tab does not break the load for the next one
                task = LoadPartitionAsync(db, queue, input, partitionId);
            }
            s_cache[key] = (task, now);
        }

        try
        {
            return await task.WaitAsync(ct).ConfigureAwait(false);
        }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            lock (s_cacheLock)
                if (s_cache.TryGetValue(key, out var cached) && cached.Task == task)
                    s_cache.Remove(key);
            throw;
        }
    }

    private static void Evict(string key)
    {
        var task = s_cache[key].Task;
        s_cache.Remove(key);
        // Free the blocks after a download that is still reading them
        task.ContinueWith(async t =>
        {
            if (!t.IsCompletedSuccessfully)
                return;
            var opened = t.Result;
            await opened.Lock.WaitAsync().ConfigureAwait(false);
            try
            {
                opened.Closed = true;
                opened.Source.Dispose();
            }
            finally
            {
                // A download that waits for the lock sees Closed and loads the partition again
                opened.Lock.Release();
            }
        }, TaskScheduler.Default);
    }

    private static async Task<OpenedPartition> LoadPartitionAsync(Connection db, IQueueRunnerService queue, DiskImageSnapshotRequestDto input, string partitionId)
    {
        var catalog = await LoadCatalogAsync(db, queue, input, CancellationToken.None).ConfigureAwait(false);
        var (browser, source) = await OpenPartitionAsync(queue, catalog, partitionId, CancellationToken.None).ConfigureAwait(false);
        return new OpenedPartition(browser, source);
    }

    private static void ValidateSnapshotRequest(DiskImageSnapshotRequestDto input)
    {
        if (string.IsNullOrWhiteSpace(input.BackupId) || input.SnapshotTime < DateTimeOffset.UnixEpoch || input.SnapshotTime.UtcDateTime.Ticks % TimeSpan.TicksPerSecond != 0)
            throw new BadRequestException("A backup ID and exact fileset timestamp are required.");
    }

    private static void ValidatePartitionId(string partitionId)
    {
        if (partitionId == null || partitionId.Length != 64 || partitionId.Any(c => !char.IsAsciiHexDigit(c)))
            throw new BadRequestException("Invalid partition ID.");
    }

    /// <summary>
    /// A logical partition, an LVM logical volume or a file system that is in the raw blocks of a partition.
    /// </summary>
    /// <param name="Number">The number of the partition for the order of the list.</param>
    /// <param name="Key">Identifies the volume in the partition.</param>
    /// <param name="Name">The name to show, or null to use the name of the partition.</param>
    /// <param name="FileSystem">The file system of the volume.</param>
    /// <param name="Ranges">The ranges of the partition that hold the volume.</param>
    private sealed record EmbeddedVolume(int Number, string Key, string? Name, FileSystemType FileSystem, IReadOnlyList<PartitionRange> Ranges);
    /// <param name="Embedded">The volume, when the blocks are those of the partition that holds it.</param>
    private sealed record Partition(string Id, string Label, string FileSystem, string MetadataPath, IReadOnlyDictionary<long, string> Blocks, EmbeddedVolume? Embedded);
    private sealed record Catalog(IBackup Backup, DateTime Time, Partition[] Partitions);

    private static string NormalizePath(string path) => path.Replace('\\', '/');

    /// <summary>
    /// Returns the folder above a folder path, in the path's own form, keeping the trailing separator.
    /// </summary>
    private static string ParentFolder(string folder)
    {
        var trimmed = folder.TrimEnd('/', '\\');
        var separator = trimmed.LastIndexOfAny(['/', '\\']);
        return separator >= 0 ? trimmed[..(separator + 1)] : folder;
    }

    /// <summary>
    /// Splits ".../disk/part_GPT_1/" into the disk folder ".../disk", the table type "GPT" and the number 1.
    /// </summary>
    private static (string Disk, string? Table, int Number) ParsePartitionFolder(string folder)
    {
        var path = folder.TrimEnd('/');
        var slash = path.LastIndexOf('/');
        var disk = slash > 0 ? path[..slash] : "/";
        var parts = path[(slash + 1)..].Split('_');
        return parts.Length == 3 && parts[0] == "part" && int.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? (disk, parts[1], number)
            : (disk, null, int.MaxValue);
    }

    /// <summary>
    /// Names a partition the way the restore tree does ("Windows (Primary, 300 MiB)"), from the metadata the backup stored
    /// for the partition folder. Without that name it falls back to "GPT partition 1". The disk is added when the version
    /// holds more than one disk, so the partitions can be told apart.
    /// </summary>
    private static string PartitionLabel(string folder, string? storedName, bool includeDisk)
    {
        var (disk, table, number) = ParsePartitionFolder(folder);
        var name = !string.IsNullOrWhiteSpace(storedName) ? storedName.Trim()
            : table != null ? $"{table} partition {number}"
            : folder.TrimEnd('/');
        return includeDisk || (string.IsNullOrWhiteSpace(storedName) && table != null) ? $"{name} ({disk})" : name;
    }

    /// <summary>
    /// Reads the display names ("diskimage:Name") the disk image source stored as metadata of the partition folders.
    /// The names are only cosmetic, so a failure leaves them out instead of failing the request.
    /// </summary>
    private static async Task<IReadOnlyDictionary<string, string>> LoadPartitionNamesAsync(IQueueRunnerService queue, IBackup backup, DateTime time, IEnumerable<string> diskFolders, CancellationToken ct)
    {
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var disk in diskFolders)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (await queue.RunImmediatelyAsync(Runner.CreateListFolderContents(backup, [disk], time, 1000, 0, true)).ConfigureAwait(false) is not IListFolderResults result)
                    continue;
                foreach (var entry in result.Entries.Items)
                    if (entry.IsDirectory && entry.Metadata != null && entry.Metadata.TryGetValue(PartitionNameMetadata, out var name) && !string.IsNullOrWhiteSpace(name))
                        names[NormalizePath(entry.Path).TrimEnd('/') + "/"] = name;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Library.Logging.Log.WriteWarningMessage(LOGTAG, "DiskImagePartitionNames", ex, "The partition names of {0} could not be read", disk);
            }
        }
        return names;
    }

    /// <summary>
    /// Lists the files of exactly one backup version.
    /// </summary>
    /// <param name="pattern">The regular expression that matches the whole path.</param>
    private static async Task<(string Path, string Normalized)[]> ListFilesAsync(IQueueRunnerService queue, IBackup backup, DateTime time, string pattern, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var task = Runner.CreateListTask(backup, [$"[{pattern}]"], false, false, false, time);
        task.ExtraOptions!["version"] = "";
        task.ExtraOptions["list-prefix-only"] = "false";
        task.ExtraOptions["list-folder-contents"] = "false";
        task.ExtraOptions["list-missing-from-source"] = "false";
        task.ExtraOptions["list-sets-only"] = "false";
        var result = await queue.RunImmediatelyAsync(task).ConfigureAwait(false) as IListResults
            ?? throw new ServerErrorException("The backup catalog could not be read.");
        ct.ThrowIfCancellationRequested();
        var sets = result.Filesets.ToArray();
        if (sets.Length != 1 || new DateTimeOffset(sets[0].Time.ToUniversalTime()).ToUnixTimeSeconds() != new DateTimeOffset(time).ToUnixTimeSeconds())
            throw new NotFoundException("The requested backup snapshot does not exist.");

        return (result.Files ?? []).Select(f => (Path: f.Path, Normalized: NormalizePath(f.Path)))
            .Where(f => !f.Normalized.Any(char.IsControl) && !f.Normalized.Split('/').Any(segment => segment is "." or ".."))
            .ToArray();
    }

    private static readonly Dictionary<string, (IReadOnlyList<EmbeddedVolume> Volumes, DateTime LastUsed)> s_embeddedVolumes = new(StringComparer.Ordinal);
    private const int MaxEmbeddedVolumeLists = 32;

    /// <summary>
    /// Finds the volumes that can be browsed in a raw partition: the logical partitions of an extended partition,
    /// the logical volumes of an LVM physical volume, or the file system of the partition itself. This takes some restores, so the result is kept for a while.
    /// A partition that cannot be read is left out, so the other partitions can still be browsed.
    /// </summary>
    private static async Task<IReadOnlyList<EmbeddedVolume>> LoadEmbeddedVolumesAsync(IQueueRunnerService queue, IBackup backup, DateTime time, string metadataPath, string firstBlockPath, CancellationToken ct)
    {
        var key = $"{backup.ID}|{new DateTimeOffset(time).ToUnixTimeSeconds()}|{metadataPath}";
        lock (s_cacheLock)
            if (s_embeddedVolumes.TryGetValue(key, out var cached) && DateTime.UtcNow - cached.LastUsed <= CacheLifetime)
            {
                s_embeddedVolumes[key] = (cached.Volumes, DateTime.UtcNow);
                return cached.Volumes;
            }

        var volumes = new List<EmbeddedVolume>();
        try
        {
            var info = await ReadPartitionInfoAsync(queue, backup, time, metadataPath, ct).ConfigureAwait(false);
            if (info.Partition is { Size: > 0 } partition)
            {
                var blockSize = info.Filesystem!.BlockSize;
                BackupBlockSource CreateSource(IReadOnlyDictionary<long, string> blocks) => new(blocks, (paths, dir, token) => RestoreFilesAsync(queue, backup, time, paths, dir, token));

                if (partition.MbrTypeByte is { } type ? LogicalPartitionReader.IsExtended(type) : partition.Type == PartitionType.Extended)
                {
                    using var source = CreateSource(await ListRawBlocksAsync(queue, backup, time, firstBlockPath, ct).ConfigureAwait(false));
                    foreach (var logical in await LogicalPartitionReader.ReadAsync(source, blockSize, partition.Size, ct).ConfigureAwait(false))
                    {
                        PartitionRange[] range = [new(logical.Offset, logical.Size)];
                        var slice = new PartitionSliceBlockSource(source, blockSize, range);
                        var (fileSystem, isLvm) = logical.FilesystemType == FileSystemType.Unknown
                            ? await RawFilesystemDetector.DetectAsync(slice, blockSize, logical.Size, ct).ConfigureAwait(false)
                            : (logical.FilesystemType, false);
                        if (fileSystem != FileSystemType.Unknown)
                            volumes.Add(new EmbeddedVolume(logical.Number, $"logical_{logical.Number}/", $"Partition {logical.Number} (Logical, {Library.Utility.Utility.FormatSizeString(logical.Size)})", fileSystem, range));
                        else if (isLvm)
                            await AddLvmVolumesAsync(slice, logical.Size, logical.Number, $"logical_{logical.Number}/", logical.Offset).ConfigureAwait(false);
                    }
                }
                else if (CanBeLinux(partition.Type))
                {
                    // Listing all the blocks is slow for a large partition, so the first one is checked before
                    FileSystemType fileSystem;
                    bool isLvm;
                    using (var first = CreateSource(new Dictionary<long, string> { [0] = firstBlockPath }))
                        (fileSystem, isLvm) = await RawFilesystemDetector.DetectAsync(first, blockSize, partition.Size, ct).ConfigureAwait(false);
                    if (fileSystem != FileSystemType.Unknown)
                        volumes.Add(new EmbeddedVolume(partition.Number, "", null, fileSystem, [new(0, partition.Size)]));
                    else if (isLvm)
                    {
                        using var source = CreateSource(await ListRawBlocksAsync(queue, backup, time, firstBlockPath, ct).ConfigureAwait(false));
                        await AddLvmVolumesAsync(source, partition.Size, partition.Number, "", 0).ConfigureAwait(false);
                    }
                }

                async Task AddLvmVolumesAsync(IImageBlockSource source, long size, int number, string parentKey, long offset)
                {
                    foreach (var volume in await LvmVolumeReader.ReadAsync(source, blockSize, size, ct).ConfigureAwait(false))
                        if (volume.FilesystemType != FileSystemType.Unknown)
                            volumes.Add(new EmbeddedVolume(number, $"{parentKey}lvm_{volume.Group}/{volume.Name}/", $"{volume.Group}/{volume.Name} (LVM, {Library.Utility.Utility.FormatSizeString(volume.Ranges.Sum(x => x.Length))})",
                                volume.FilesystemType, volume.Ranges.Select(x => x with { Offset = x.Offset + offset }).ToArray()));
                }
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or NotFoundException))
        {
            Library.Logging.Log.WriteWarningMessage(LOGTAG, "DiskImageEmbeddedVolumes", ex, "The volumes in a partition could not be read with {0}", metadataPath);
            return [];
        }

        lock (s_cacheLock)
        {
            while (s_embeddedVolumes.Count >= MaxEmbeddedVolumeLists)
                s_embeddedVolumes.Remove(s_embeddedVolumes.MinBy(x => x.Value.LastUsed).Key);
            s_embeddedVolumes[key] = (volumes, DateTime.UtcNow);
        }
        return volumes;
    }

    /// <summary>
    /// Leaves out the partition types that are never used for Linux, to save reading their first block from the backup.
    /// Not only the LVM type is accepted, as some installers use the general type for Linux.
    /// </summary>
    private static bool CanBeLinux(PartitionType type)
        => type is not (PartitionType.EFI or PartitionType.Recovery or PartitionType.MicrosoftReserved or PartitionType.Protective or PartitionType.BIOSBoot
            or PartitionType.AppleHFS or PartitionType.AppleAPFS or PartitionType.AppleBoot);

    /// <summary>
    /// Lists the blocks of a raw partition, which can be many, so it is only done for one that holds other volumes.
    /// </summary>
    private static async Task<IReadOnlyDictionary<long, string>> ListRawBlocksAsync(IQueueRunnerService queue, IBackup backup, DateTime time, string firstBlockPath, CancellationToken ct)
        => (await ListFilesAsync(queue, backup, time, Regex.Escape(firstBlockPath[..^16]) + "[0-9A-Fa-f]{16}", ct).ConfigureAwait(false))
            .ToDictionary(f => long.Parse(f.Normalized[^16..], NumberStyles.HexNumber, CultureInfo.InvariantCulture), f => f.Path);

    private static async Task<Catalog> LoadCatalogAsync(Connection db, IQueueRunnerService queue, DiskImageSnapshotRequestDto input, CancellationToken ct)
    {
        var time = input.SnapshotTime.UtcDateTime;
        ValidateSnapshotRequest(input);
        var backup = db.GetBackup(input.BackupId) ?? throw new NotFoundException("Backup not found.");
        if (backup.IsTemporary || backup.OperationType != OperationType.Backup)
            throw new BadRequestException("Disk image browsing requires a configured backup with a local database.");

        ct.ThrowIfCancellationRequested();
        // The file list selects the newest fileset at or before the time, so the exact snapshot is checked first
        var filesets = await queue.RunImmediatelyAsync(Runner.CreateListFilesetsTask(backup, new Dictionary<string, string?> { ["number-of-retries"] = "0" })).ConfigureAwait(false) as IListFilesetResults
            ?? throw new ServerErrorException("The backup versions could not be read.");
        var epoch = new DateTimeOffset(time).ToUnixTimeSeconds();
        if (!filesets.Filesets.Any(f => new DateTimeOffset(f.Time.ToUniversalTime()).ToUnixTimeSeconds() == epoch))
            throw new NotFoundException("The requested backup snapshot does not exist.");

        // The filter matches the whole path
        var files = await ListFilesAsync(queue, backup, time, @".*(?:[\\/]partitioninfo\.json|[\\/]fs_(?:NTFS|FAT32|Ext[234])[\\/][0-9A-Fa-f]{16}|[\\/]part_[A-Za-z]+_[0-9]+[\\/]fs_Unknown[\\/]0{16})", ct).ConfigureAwait(false);
        var metadata = files.Where(f => f.Normalized.EndsWith("/" + PartitionInfoMetadata.FileName, StringComparison.Ordinal))
            .ToDictionary(f => f.Normalized[..^PartitionInfoMetadata.FileName.Length], f => f.Path, StringComparer.Ordinal);
        var found = files.Select(f => (f.Path, Match: BrowsableBlock.Match(f.Normalized)))
            .Where(x => x.Match.Success)
            .GroupBy(x => x.Match.Groups["folder"].Value, StringComparer.Ordinal)
            .Where(g => metadata.ContainsKey(g.Key))
            .Select(g =>
            {
                // A partition has one file system folder; should there be more, the first one is used
                var fileSystem = g.First().Match.Groups["fs"].Value;
                return (Folder: g.Key, FileSystem: fileSystem, Blocks: g.Where(x => x.Match.Groups["fs"].Value == fileSystem)
                    .ToDictionary(x => long.Parse(x.Match.Groups["offset"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture), x => x.Path));
            })
            .Where(p => p.Blocks.ContainsKey(0))
            .ToArray();

        // Logical partitions and LVM logical volumes are in the blocks of the partition that holds them
        var embedded = new List<(string Folder, EmbeddedVolume Volume, IReadOnlyDictionary<long, string> Blocks)>();
        foreach (var (path, match) in files.Select(f => (f.Path, Match: RawBlock.Match(f.Normalized))).Where(x => x.Match.Success))
        {
            var folder = match.Groups["folder"].Value;
            if (!metadata.TryGetValue(folder, out var metadataPath))
                continue;
            var volumes = await LoadEmbeddedVolumesAsync(queue, backup, time, metadataPath, path, ct).ConfigureAwait(false);
            if (volumes.Count == 0)
                continue;
            var blocks = await ListRawBlocksAsync(queue, backup, time, path, ct).ConfigureAwait(false);
            embedded.AddRange(volumes.Select(v => (folder, v, blocks)));
        }

        // The list operation takes the paths as stored, so the disk folders are taken from the stored partitioninfo.json paths
        var diskFolders = found.Select(p => p.Folder).Concat(embedded.Where(p => p.Volume.Name == null).Select(p => p.Folder))
            .Select(folder => ParentFolder(metadata[folder][..^PartitionInfoMetadata.FileName.Length])).Distinct(StringComparer.Ordinal).ToArray();
        var names = diskFolders.Length == 0 ? new Dictionary<string, string>() : await LoadPartitionNamesAsync(queue, backup, time, diskFolders, ct).ConfigureAwait(false);
        var severalDisks = found.Select(p => p.Folder).Concat(embedded.Select(p => p.Folder)).Select(p => ParsePartitionFolder(p).Disk).Distinct(StringComparer.Ordinal).Count() > 1;

        var partitions = found
            .Select(p => (p.Folder, ParsePartitionFolder(p.Folder).Number, Partition: new Partition(PartitionId(p.Folder),
                PartitionLabel(p.Folder, names.GetValueOrDefault(p.Folder), severalDisks), p.FileSystem, metadata[p.Folder], p.Blocks, null)))
            .Concat(embedded.Select(p => (p.Folder, p.Volume.Number, Partition: new Partition(PartitionId(p.Folder + p.Volume.Key),
                PartitionLabel(p.Folder, p.Volume.Name ?? names.GetValueOrDefault(p.Folder), severalDisks), p.Volume.FileSystem.ToString(), metadata[p.Folder], p.Blocks, p.Volume))))
            .OrderBy(p => ParsePartitionFolder(p.Folder).Disk, StringComparer.Ordinal)
            .ThenBy(p => p.Number)
            .ThenBy(p => p.Folder, StringComparer.Ordinal)
            .Select(p => p.Partition)
            .ToArray();
        return new Catalog(backup, time, partitions);
    }

    /// <summary>
    /// Restores exactly the given paths of a backup version into a folder.
    /// </summary>
    private static async Task RestoreFilesAsync(IQueueRunnerService queue, IBackup backup, DateTime time, string[] paths, string dir, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // A plain path is looked up directly, which is much faster than a regular expression per block;
        // a path with wildcard characters (such as \\?\ on Windows) is matched exactly with one
        var exactPaths = paths.Select(path => path.IndexOfAny(['*', '?', '[', '{']) < 0 ? path : $@"[\A{Regex.Escape(path)}\z]").ToArray();
        var task = Runner.CreateRestoreTask(backup, exactPaths, null, time, dir, false, false, true, null,
            new Dictionary<string, string?>
            {
                [Library.Main.Options.RESTORE_EXACT_TIME_OPTION] = "true",
                ["version"] = "",
                ["restore-all-files"] = "false",
                ["restore-legacy"] = "false",
                ["allow-restore-through-symlinks"] = "false",
                ["disable-ads-restore"] = "true",
                ["no-local-blocks"] = "true",
                ["dry-run"] = "false"
            });
        try
        {
            var response = await queue.RunImmediatelyAsync(task).ConfigureAwait(false);
            if (response == null || response.Interrupted || response.ParsedResult is ParsedResultType.Error or ParsedResultType.Fatal)
                throw new ServerErrorException("Could not restore the requested disk image blocks.");
        }
        catch (UserInformationException ex) when (ex.HelpID == "NoBackupAtDate")
        {
            throw new NotFoundException("The requested backup snapshot does not exist.");
        }
        token.ThrowIfCancellationRequested();
    }

    /// <summary>
    /// Reads and checks the description the backup stored for a partition; its file system part is always set.
    /// </summary>
    private static async Task<PartitionInfoMetadata> ReadPartitionInfoAsync(IQueueRunnerService queue, IBackup backup, DateTime time, string metadataPath, CancellationToken ct)
    {
        using var folder = new TempFolder();
        await RestoreFilesAsync(queue, backup, time, [metadataPath], folder, ct).ConfigureAwait(false);
        var path = Directory.EnumerateFiles(folder, PartitionInfoMetadata.FileName, new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }).SingleOrDefault();
        if (path == null || new FileInfo(path).Length > MaxPartitionMetadataSize)
            throw new ServerErrorException("Could not read the partition metadata.");
        var info = PartitionInfoMetadata.FromJson(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        if (info?.Version != PartitionInfoMetadata.CurrentVersion || info.Filesystem is not { BlockSize: >= 512 and <= 16 * 1024 * 1024 } fs || fs.BlockSize % 512 != 0)
            throw new BadRequestException("Unsupported partition metadata.");
        return info;
    }

    private static string PartitionId(string folder) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder)));

    private static async Task<(IImageBrowser Browser, BackupBlockSource Source)> OpenPartitionAsync(IQueueRunnerService queue, Catalog catalog,
        string partitionId, CancellationToken ct)
    {
        ValidatePartitionId(partitionId);
        var partition = catalog.Partitions.FirstOrDefault(p => p.Id == partitionId) ?? throw new NotFoundException("Partition not found.");
        var info = await ReadPartitionInfoAsync(queue, catalog.Backup, catalog.Time, partition.MetadataPath, ct).ConfigureAwait(false);
        var fs = info.Filesystem!;
        // The blocks are only read as the file system the partition was backed up as
        // and a volume in the raw blocks of a partition that has none
        if (!string.Equals(fs.Type.ToString(), partition.Embedded != null ? nameof(FileSystemType.Unknown) : partition.FileSystem, StringComparison.Ordinal))
            throw new BadRequestException("The partition metadata does not match its file system.");

        BackupBlockSource CreateSource() => new(partition.Blocks, (paths, dir, token) => RestoreFilesAsync(queue, catalog.Backup, catalog.Time, paths, dir, token));
        IImageBlockSource Slice(BackupBlockSource blocks) => partition.Embedded is { } volume
            ? new PartitionSliceBlockSource(blocks, fs.BlockSize, volume.Ranges)
            : blocks;
        var source = CreateSource();
        try
        {
            var blocks = Slice(source);
            IImageBrowser browser = partition.FileSystem switch
            {
                "NTFS" => new NtfsImageBrowser(blocks, fs.BlockSize),
                "FAT32" => new FatImageBrowser(blocks, fs.BlockSize),
                // The source of the folders holds no blocks between the reads, so only the other one is disposed
                "Ext2" or "Ext3" or "Ext4" => new ExtImageBrowser(Slice(CreateSource()), blocks, fs.BlockSize),
                "XFS" => new XfsImageBrowser(Slice(CreateSource()), blocks, fs.BlockSize),
                _ => throw new BadRequestException("The file system of the partition cannot be browsed.")
            };
            // The partition is listed before its file system is read, so the reason is given when it is opened
            try
            {
                await browser.LoadAsync(ct).ConfigureAwait(false);
            }
            catch (NotSupportedException ex)
            {
                throw new UserInformationException($"This partition cannot be browsed: {ex.Message}", "DiskImageBrowseUnsupportedPartition");
            }
            catch (InvalidDataException ex)
            {
                throw new UserInformationException($"This partition cannot be read from the disk image: {ex.Message}", "DiskImageBrowseDamagedPartition");
            }
            return (browser, source);
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }
}
