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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Snapshots;

/// <summary>
/// A listed file or folder that cannot be examined, such as an entry of a folder that may be
/// listed but not entered. Nothing of it can be read, so it cannot be backed up.
/// It is passed on instead of being dropped, so the backup can warn about it if the filters
/// would include it.
/// </summary>
/// <param name="path">The listed path</param>
/// <param name="isFolder">True if the entry was listed as a folder</param>
/// <param name="failure">The failure from examining the path</param>
public sealed class InaccessibleEntry(string path, bool isFolder, Exception failure) : ISourceProviderEntry
{
    /// <summary>
    /// The failure from examining the path
    /// </summary>
    public Exception Failure => failure;

    /// <inheritdoc/>
    public bool IsFolder => isFolder;
    /// <inheritdoc/>
    public bool IsMetaEntry => false;
    /// <inheritdoc/>
    public bool IsRootEntry => false;
    /// <inheritdoc/>
    public DateTime CreatedUtc => default;
    /// <inheritdoc/>
    public DateTime LastModificationUtc => default;
    /// <inheritdoc/>
    public string Path => path;
    /// <inheritdoc/>
    public long Size => -1;
    /// <inheritdoc/>
    public bool IsSymlink => false;
    /// <inheritdoc/>
    public string? SymlinkTarget => null;

    /// <summary>
    /// The attributes, with Hidden for a name that starts with a dot as for other entries on Linux and macOS
    /// </summary>
    public FileAttributes Attributes
    {
        get
        {
            var name = path.TrimEnd(System.IO.Path.DirectorySeparatorChar);
            name = name.Substring(name.LastIndexOf(System.IO.Path.DirectorySeparatorChar) + 1);
            var attributes = isFolder ? FileAttributes.Directory : FileAttributes.Normal;
            return !OperatingSystem.IsWindows() && name.StartsWith('.') ? attributes | FileAttributes.Hidden : attributes;
        }
    }

    /// <inheritdoc/>
    public bool IsSpecialFile => false;
    /// <inheritdoc/>
    public bool IsCharacterDevice => false;
    /// <inheritdoc/>
    public bool IsAlternateStream => false;
    /// <inheritdoc/>
    public string? HardlinkTargetId => null;

    /// <inheritdoc/>
    public Task<Stream> OpenRead(CancellationToken cancellationToken)
        => Task.FromException<Stream>(failure);

    /// <inheritdoc/>
    public Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(new Dictionary<string, string?>());

    /// <inheritdoc/>
    public Task<bool> FileExists(string filename, CancellationToken cancellationToken)
        => Task.FromResult(false);

    /// <inheritdoc/>
    public IAsyncEnumerable<ISourceProviderEntry> Enumerate(CancellationToken cancellationToken)
        => AsyncEnumerable.Empty<ISourceProviderEntry>();
}
