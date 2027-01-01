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

using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.Interface;

/// <summary>
/// An entry that can list the keys of its extended attributes without reading the minor
/// metadata, which also holds the values and what else the source records
/// </summary>
public interface IExtendedAttributeKeysEntry
{
    /// <summary>
    /// Gets the keys that <see cref="ISourceProviderEntry.GetMinorMetadata"/> gives the extended
    /// attributes of the entry. A key can be listed here and not be in the metadata, so a key
    /// that is found is confirmed with the metadata.
    /// </summary>
    /// <param name="cancellationToken">A token that can be used to cancel the operation</param>
    /// <returns>The keys, or <c>null</c> if they can only be found by reading the metadata</returns>
    Task<IReadOnlyCollection<string>?> GetExtendedAttributeKeys(CancellationToken cancellationToken);
}

/// <summary>
/// An entry that can tell if its size is already read, so <see cref="ISourceProviderEntry.Size"/>
/// answers without asking the source
/// </summary>
public interface IReadAheadSizeEntry
{
    /// <summary>
    /// <c>true</c> if the size is already read, <c>false</c> if reading it asks the source
    /// </summary>
    bool IsSizeRead { get; }
}
