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

namespace Duplicati.WebserverCore.Dto.V2;

/// <summary>
/// Identifies a single backup snapshot by its fileset timestamp, not by the
/// relative version number, which changes when a new backup is taken.
/// </summary>
public record DiskImageSnapshotRequestDto(string BackupId, DateTimeOffset SnapshotTime);

/// <summary>
/// Requests one page from a folder of an NTFS, FAT32, ext2, ext3, ext4 or XFS partition or logical volume. A null record selects the root.
/// The partition identifier is issued by the server; it is not an archive path.
/// </summary>
public sealed record DiskImageFolderRequestDto(string BackupId, DateTimeOffset SnapshotTime, string PartitionId,
    long? FolderRecord = null, int Page = 0, int PageSize = 100) : DiskImageSnapshotRequestDto(BackupId, SnapshotTime);

/// <summary>
/// Downloads an exact directory entry, including the selected name of a hard link.
/// The name is matched against the backup, never used as a local path.
/// </summary>
public sealed record DiskImageFileRequestDto(string BackupId, DateTimeOffset SnapshotTime, string PartitionId,
    long ParentRecord, long FileRecord, string Name) : DiskImageSnapshotRequestDto(BackupId, SnapshotTime);

/// <summary>
/// A supported partition of the requested snapshot.
/// </summary>
public sealed record DiskImagePartitionDto(string Id, string Label);

/// <summary>
/// A directory entry in the requested snapshot.
/// </summary>
public sealed record DiskImageEntryDto(long Record, long ParentRecord, string Name, bool IsDirectory, long Size, DateTime LastModified);

/// <summary>
/// One page of the entries of a folder.
/// </summary>
public sealed record DiskImageFolderResponseDto : PagedResponseEnvelope<DiskImageEntryDto>
{
    /// <summary>
    /// True if the file system was in use during the backup. The latest changes to its files and folders
    /// can then be missing, and a file that was changed can have the wrong content.
    /// </summary>
    public required bool WasInUse { get; init; }
}
