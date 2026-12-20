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
/// The request DTO for listing the source paths the backup of a version failed on.
/// </summary>
public sealed record ListFailedPathsRequestDto
{
    /// <summary>
    /// The backup ID.
    /// </summary>
    public required string BackupId { get; init; }

    /// <summary>
    /// The version to list, as reported by the list-filesets endpoint.
    /// </summary>
    public required long Version { get; init; }
}

/// <summary>
/// The response DTO for listing the source paths the backup of a version failed on.
/// </summary>
public sealed record ListFailedPathsResponseDto
{
    /// <summary>
    /// The version.
    /// </summary>
    public required long Version { get; init; }

    /// <summary>
    /// The timestamp of the version.
    /// </summary>
    public required DateTime Time { get; init; }

    /// <summary>
    /// False if the version does not record the paths, as it was made by an
    /// older release or the backup failed on too many paths to keep them.
    /// </summary>
    public required bool Recorded { get; init; }

    /// <summary>
    /// The paths, ordered by path.
    /// </summary>
    public required ListFailedPathsResponseItem[] Paths { get; init; }
}

/// <summary>
/// A source path the backup of a version failed on.
/// </summary>
public sealed record ListFailedPathsResponseItem
{
    /// <summary>
    /// The path.
    /// </summary>
    public required string Path { get; init; }

    /// <summary>
    /// The id of the warning that tells why the path failed, such as FileLocked.
    /// </summary>
    public required string Reason { get; init; }

    /// <summary>
    /// True if the path is in the version anyway, such as a file whose metadata could not be read.
    /// </summary>
    public required bool InVersion { get; init; }
}
