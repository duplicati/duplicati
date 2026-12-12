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
/// The sources and filters of a backup, to find how much each file type would take
/// </summary>
public class AnalyzeSizesRequestDto
{
    /// <summary>
    /// The source paths of the backup
    /// </summary>
    public string[]? Sources { get; set; }

    /// <summary>
    /// The filters of the backup, in the same form as the test-filter request
    /// </summary>
    public string[]? Filters { get; set; }

    /// <summary>
    /// The backup options that decide which files are taken, such as exclude-files-attributes.
    /// Options that do not change which files are taken are ignored.
    /// </summary>
    public Dictionary<string, string>? Options { get; set; }
}

/// <summary>
/// The files of one extension that the backup would take
/// </summary>
public record AnalyzeSizesExtensionItem
{
    /// <summary>
    /// The extension in lower case with the dot, or an empty string for files without one
    /// </summary>
    public string Extension { get; set; } = "";

    /// <summary>
    /// The number of files
    /// </summary>
    public long FileCount { get; set; }

    /// <summary>
    /// The total size of the files in bytes
    /// </summary>
    public long FileSize { get; set; }
}

/// <summary>
/// How much the backup would take, in total and by file extension
/// </summary>
public record AnalyzeSizesResponseItem
{
    /// <summary>
    /// The number of files the backup would take
    /// </summary>
    public long FileCount { get; set; }

    /// <summary>
    /// The total size of the files in bytes
    /// </summary>
    public long FileSize { get; set; }

    /// <summary>
    /// The extensions, largest total size first
    /// </summary>
    public AnalyzeSizesExtensionItem[] Extensions { get; set; } = [];
}

/// <summary>
/// The response of the analyze-sizes request
/// </summary>
public record AnalyzeSizesResponseDto : ResponseEnvelope<AnalyzeSizesResponseItem>
{
    /// <summary>
    /// Creates a successful response
    /// </summary>
    public static AnalyzeSizesResponseDto Create(AnalyzeSizesResponseItem data)
        => new AnalyzeSizesResponseDto()
        {
            Success = true,
            Error = null,
            StatusCode = "OK",
            Data = data
        };

    /// <summary>
    /// Creates a failed response
    /// </summary>
    public static AnalyzeSizesResponseDto CreateError(string error, string statusCode)
        => new AnalyzeSizesResponseDto()
        {
            Success = false,
            Error = error,
            StatusCode = statusCode,
            Data = null
        };
}
