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

using System.IO;
using System.Threading;
using System.Threading.Tasks;


namespace Duplicati.Library.Interface;

/// <summary>
/// A restore destination that can give a file it holds another name. A restore writes a file that
/// is not in the destination yet under another name, and gives it its own name once it is
/// complete, so a restore that stops part way does not leave a file that looks restored.
/// </summary>
public interface IRestoreFileRenamer
{
    /// <summary>
    /// Opens a file under its other name for reading and writing, and creates it if it is not there.
    /// The file holds restored data before it has its permissions, so where the destination has
    /// permissions, only the user that runs the restore can access it. It keeps that limit when it
    /// is given its own name, until its metadata is written or <see cref="ApplyDefaultPermissions"/> is called.
    /// </summary>
    /// <param name="path">The path of the file under its other name</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>The stream to read and write the file with</returns>
    Task<Stream> OpenTemporaryFile(string path, CancellationToken cancel);

    /// <summary>
    /// Gives a file that was opened with <see cref="OpenTemporaryFile"/> the permissions a new file
    /// has in the destination, unless it has got its permissions since, from its metadata or from
    /// an earlier call. It is called once the file has its own name and its metadata is restored
    /// or skipped, so a file whose metadata gave it no permissions is not left limited.
    /// </summary>
    /// <param name="path">The path of the file under its own name</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>A task that completes when the file has its permissions</returns>
    Task ApplyDefaultPermissions(string path, CancellationToken cancel);

    /// <summary>
    /// Gives a file another name
    /// </summary>
    /// <param name="sourcePath">The path of the file</param>
    /// <param name="targetPath">The new path, where there is no file</param>
    /// <param name="cancel">The cancellation token</param>
    /// <returns>A task that completes when the file has the new name</returns>
    Task RenameFile(string sourcePath, string targetPath, CancellationToken cancel);
}
