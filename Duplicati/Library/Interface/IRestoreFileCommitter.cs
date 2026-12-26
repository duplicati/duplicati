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
/// A restore destination that keeps what is written to a file on this machine until the file is
/// complete, such as one that uploads it. A restore commits each file once its content is checked
/// and its metadata is written, and discards it otherwise.
/// </summary>
public interface IRestoreFileCommitter
{
    /// <summary>
    /// Starts a new file in place of the one at the destination if that one has another length, so
    /// its content does not have to be fetched to find out that it differs. The one at the
    /// destination is left as it is until the new one is committed.
    /// </summary>
    /// <param name="path">The path of the file</param>
    /// <param name="length">The length the file should have</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns><c>true</c> if a new file was started; <c>false</c> if the content must be compared</returns>
    Task<bool> ReplaceFileOfOtherLength(string path, long length, CancellationToken cancel);

    /// <summary>
    /// Puts a file at the destination, if anything was written to it, and lets go of what is kept
    /// for it. When this fails, the file is still kept, until it is discarded.
    /// </summary>
    /// <param name="path">The path of the file</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>A task that completes when the file is at the destination</returns>
    Task CommitFile(string path, CancellationToken cancel);

    /// <summary>
    /// Lets go of what is kept for a file, without changing the destination. Nothing happens when
    /// nothing is kept for it.
    /// </summary>
    /// <param name="path">The path of the file</param>
    void DiscardFile(string path);
}
