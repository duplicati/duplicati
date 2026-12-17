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
namespace Duplicati.WebserverCore.Dto;

/// <summary>
/// DTO for the restore endpoint
/// </summary>
/// <param name="paths">The paths to restore</param>
/// <param name="filters">The filters that are applied to the paths, in order, where the first match decides. Each is an expression prefixed with <c>-</c> to leave out or <c>+</c> to include what it matches. An entry that matches no filter is restored, unless all filters are includes. A filter never adds an entry that is outside the paths.</param>
/// <param name="passphrase">The passphrase to use for decryption</param>
/// <param name="time">The time to restore to</param>
/// <param name="restore_path">The path to restore to</param>
/// <param name="overwrite">Whether to overwrite existing files</param>
/// <param name="permissions">Whether to restore permissions</param>
/// <param name="skip_metadata">Whether to skip metadata</param>
/// <param name="connection_string_id">The connection string ID to use, if the destination is a masked remote source</param>
/// <param name="source_prefix">The source prefix to use, if the destination is a masked remote source</param>
/// <param name="options">Additional options to apply to the restore operation, with or without the leading dashes</param>
/// <param name="download">Whether to restore to a temporary folder for the browser to download, instead of to a path</param>
public sealed record RestoreInputDto(
    string[]? paths,
    string[]? filters,
    string? passphrase,
    string time,
    string? restore_path,
    bool? overwrite,
    bool? permissions,
    bool? skip_metadata,
    long? connection_string_id,
    string? source_prefix,
    Dictionary<string, string?>? options = null,
    bool? download = null);
