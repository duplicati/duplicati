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

using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Duplicati.Library.Interface;

/// <summary>
/// What the backup that is restored holds at a path
/// </summary>
public enum RestoreEntryKind
{
    /// <summary>The backup has no entry with the path</summary>
    NotInBackup,
    /// <summary>The backup has a file with the path</summary>
    File,
    /// <summary>The backup has a folder with the path</summary>
    Folder,
    /// <summary>The backup has a symbolic link with the path</summary>
    Symlink
}

/// <summary>
/// Looks up what the backup that is restored holds at a path
/// </summary>
/// <param name="path">The path in the destination; the path of a folder ends with a directory separator</param>
/// <param name="cancel">The cancellation token</param>
/// <returns>What the backup holds at the path</returns>
public delegate Task<RestoreEntryKind> RestoreEntryLookup(string path, CancellationToken cancel);

/// <summary>
/// A restore destination that does not write through a symbolic link, or a junction, that is in the
/// place of something the backup holds as a folder or a file. A restore to the original location
/// writes where others may have write access, and a link they put in the place of a folder would
/// otherwise send the restored files to where the link points, with the rights of the restore.
/// </summary>
public interface IRestoreLinkGuard
{
    /// <summary>
    /// Sets the lookup the destination asks when it meets a link on the way to a path it is to write
    /// </summary>
    /// <param name="lookup">The lookup of what the backup holds at a path</param>
    void SetBackupEntryLookup(RestoreEntryLookup lookup);
}
