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
/// The request DTO for purging files from a backup.
/// </summary>
public sealed record PurgeFilesRequestDto
{
    /// <summary>
    /// The backup ID to purge files from.
    /// </summary>
    public required string BackupId { get; init; }

    /// <summary>
    /// The paths or filter expressions selecting the files to purge.
    /// If not set, <see cref="Filters"/> selects the files, as it did before this field was added.
    /// </summary>
    public string[]? Paths { get; init; }

    /// <summary>
    /// The filters to apply inside <see cref="Paths"/>, each prefixed with <c>-</c> or <c>+</c>. The first match
    /// decides, and an entry that the filters leave out is not purged. Filters never add anything outside the paths.
    /// If <see cref="Paths"/> is not set, this is instead the paths or filter expressions to purge, without a prefix.
    /// </summary>
    public string[]? Filters { get; init; }

    /// <summary>
    /// The versions to purge the files from. Each version is a non-negative integer
    /// corresponding to a fileset version reported by the list-filesets endpoint.
    /// If not set, the files are purged from all versions.
    /// </summary>
    public long[]? Versions { get; init; }

    /// <summary>
    /// A flag indicating whether to suppress automatic compaction after purging the files.
    /// If set, it is passed as the no-auto-compact option of this operation only, and it overrides
    /// the setting of the backup without changing it. A value of <c>false</c> does not force a compact;
    /// the usual checks decide whether one is needed. If not set, the setting of the backup is used.
    /// </summary>
    public bool? SuppressCompact { get; init; }
}
