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

#nullable enable

namespace Duplicati.Library.Interface;

/// <summary>
/// A problem found when the restored data was checked
/// </summary>
/// <param name="Item">The part of the restored data with the problem, for example a partition</param>
/// <param name="Expected">What the backup describes</param>
/// <param name="Actual">What the restored data holds</param>
/// <param name="DescribesSource"><c>true</c> if the problem is in the data as it was backed up, rather than a fault of the
/// restore: two copies of a structure that already differed on the source, or a part that the backup did not include</param>
public sealed record RestoreVerificationProblem(string Item, string Expected, string Actual, bool DescribesSource);

/// <summary>
/// A restore destination that can check the data it has written, after <see cref="IRestoreDestinationProvider.Finalize"/>.
/// The restore test uses it to check that restored data is usable as a whole, beyond the hashes of the
/// single files, for example that a restored disk has a valid partition table and readable file systems.
/// </summary>
public interface IRestoreDestinationVerifier
{
    /// <summary>
    /// Tells whether an item is restored when only part of the data is restored for a quick check
    /// </summary>
    /// <param name="relativePath">The path of the item below the restored folder, using either directory separator</param>
    /// <returns><c>true</c> if the quick check needs the item</returns>
    bool IsNeededForPartialVerification(string relativePath);

    /// <summary>
    /// Checks the data that was restored to the destination
    /// </summary>
    /// <param name="partial"><c>true</c> if only part of the data was restored on purpose, so only the parts that were restored are checked</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The problems found, empty if the restored data is usable</returns>
    Task<IReadOnlyList<RestoreVerificationProblem>> VerifyRestoredDataAsync(bool partial, CancellationToken cancel);
}
