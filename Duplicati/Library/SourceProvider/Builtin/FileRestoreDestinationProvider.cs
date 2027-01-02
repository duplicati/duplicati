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

using System.Collections.Concurrent;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Snapshots;

namespace Duplicati.Library.SourceProvider;

public class FileRestoreDestinationProvider(string mountedPath, bool allowRestoreOutsideTargetDirectory, bool allowRestoreThroughSymlinks, bool overwrite) : IRestoreDestinationProvider, IRestoreFileRenamer, IRestoreLinkGuard
{
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<FileRestoreDestinationProvider>();
    private static readonly string DIRSEP = Path.DirectorySeparatorChar.ToString();

    /// <summary>
    /// What the last part of a path that is written is to be
    /// </summary>
    private enum WrittenEntry
    {
        /// <summary>A file, which is not written through a link in its place</summary>
        File,
        /// <summary>A folder, which is not written through a link in its place</summary>
        Folder,
        /// <summary>The entry itself is replaced or removed, so only the folders that hold it are checked</summary>
        Replaced
    }

    /// <summary>
    /// The lookup of what the backup holds at a path, set for a restore to the original location
    /// </summary>
    private RestoreEntryLookup? m_entryLookup;

    /// <summary>
    /// What the backup holds at the paths of the links that were met, so each is looked up once
    /// </summary>
    private readonly ConcurrentDictionary<string, RestoreEntryKind> m_linkEntryKinds = new(StringComparer.Ordinal);

    /// <summary>
    /// The files that only the current user can access because they were written under another
    /// name, and that have not got the permissions they are to end with yet
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> m_ownerOnlyFiles = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public void SetBackupEntryLookup(RestoreEntryLookup lookup)
        => m_entryLookup = lookup;

    /// <inheritdoc />
    public string TargetDestination => mountedPath;

    /// <inheritdoc />
    public async Task ClearReadOnlyAttribute(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.File, cancel).ConfigureAwait(false);
        var currentAttr = SystemIO.IO_OS.GetFileAttributes(new PathString(path));
        SystemIO.IO_OS.SetFileAttributes(new PathString(path), currentAttr & ~FileAttributes.ReadOnly);
    }

    /// <inheritdoc />
    public async Task<bool> CreateFolderIfNotExists(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.Folder, cancel).ConfigureAwait(false);
        if (SystemIO.IO_OS.DirectoryExists(new PathString(path)))
            return false;

        SystemIO.IO_OS.DirectoryCreate(new PathString(path));
        return true;
    }

    /// <inheritdoc />
    public async Task DeleteFile(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.Replaced, cancel).ConfigureAwait(false);
        if (StaysInsideTarget)
        {
            using var folder = OpenContainingFolder(path);
            folder.DeleteFile(Path.GetFileName(path));
        }
        else
            SystemIO.IO_OS.FileDelete(new PathString(path));
        m_ownerOnlyFiles.TryRemove(path, out _);
    }

    /// <inheritdoc />
    public async Task RenameFile(string sourcePath, string targetPath, CancellationToken cancel)
    {
        VerifyPath(sourcePath);
        VerifyPath(targetPath);
        // A move takes the place of a link, it does not write through it
        await VerifyNoLinkInPlaceOfEntry(sourcePath, WrittenEntry.Replaced, cancel).ConfigureAwait(false);
        await VerifyNoLinkInPlaceOfEntry(targetPath, WrittenEntry.Replaced, cancel).ConfigureAwait(false);
        if (StaysInsideTarget)
        {
            using var sourceFolder = OpenContainingFolder(sourcePath);
            using var targetFolder = OpenContainingFolder(targetPath);
            sourceFolder.MoveFile(Path.GetFileName(sourcePath), targetFolder, Path.GetFileName(targetPath));
        }
        else
            SystemIO.IO_OS.FileMove(new PathString(sourcePath), new PathString(targetPath));

        // The file keeps its permissions under its new name
        if (m_ownerOnlyFiles.TryRemove(sourcePath, out _))
            m_ownerOnlyFiles[targetPath] = true;
    }

    /// <inheritdoc />
    public async Task<Stream> OpenTemporaryFile(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.File, cancel).ConfigureAwait(false);

        // The data is written before the permissions from the backup are, and a new file can
        // be read by whoever the folder or the umask lets in. A file that a restore left
        // behind when it was stopped is limited in the same way before it is written again.
        Exception? limitError;
        var stream = StaysInsideTarget
            ? OpenInsideTarget(path, FileAccess.ReadWrite, true, out limitError)
            : SystemIO.IO_OS.FileOpenReadWriteOwnerOnly(new PathString(path), false, out limitError);
        if (limitError == null)
            m_ownerOnlyFiles[path] = true;
        return stream;
    }

    /// <inheritdoc />
    public Task ApplyDefaultPermissions(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        ReleaseOwnerOnlyFile(path);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops tracking a file that only the current user can access, and gives it the
    /// permissions of a new file
    /// </summary>
    /// <param name="path">The path of the file</param>
    private void ReleaseOwnerOnlyFile(string path)
    {
        if (!m_ownerOnlyFiles.TryRemove(path, out _))
            return;

        try
        {
            SystemIO.IO_OS.FileSetPermissionDefault(new PathString(path));
        }
        catch (Exception ex)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "DefaultPermissionsNotSet", ex, "Failed to give \"{0}\" the permissions of a new file, so only the user that ran the restore can access it: {1}", path, ex.Message);
        }
    }

    /// <summary>
    /// Whether the metadata holds permissions that are applied on this system
    /// </summary>
    /// <param name="metadata">The metadata of the entry</param>
    /// <returns><c>true</c> if restoring the permissions sets who can access the entry</returns>
    private static bool HasStoredPermissions(Dictionary<string, string?> metadata)
    {
        if (OperatingSystem.IsWindows())
            return metadata.ContainsKey("win-ext:accessrules") || metadata.ContainsKey("win-ext:accessrulesprotected");

        // A value that cannot be read is skipped when the metadata is applied
        var parts = metadata.GetValueOrDefault("unix:uid-gid-perm")?.Split('-');
        return parts != null && parts.Length == 3 && parts.All(x => long.TryParse(x, out _));
    }

    /// <inheritdoc />
    public async Task DeleteFolder(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.Replaced, cancel).ConfigureAwait(false);
        SystemIO.IO_OS.DirectoryDelete(new PathString(path), true);
    }

    /// <inheritdoc />
    public void Dispose()
    {
    }

    /// <inheritdoc />
    public Task<bool> FileExists(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        return Task.FromResult(SystemIO.IO_OS.FileExists(new PathString(path)));
    }

    /// <inheritdoc />
    public Task<long> GetFileLength(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        return Task.FromResult(SystemIO.IO_OS.FileLength(new PathString(path)));
    }

    /// <inheritdoc />
    public Task<bool> HasReadOnlyAttribute(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        var currentAttr = SystemIO.IO_OS.GetFileAttributes(new PathString(path));
        return Task.FromResult(currentAttr.HasFlag(FileAttributes.ReadOnly));
    }

    /// <inheritdoc />
    public Task Initialize(CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task Finalize(Action<double>? progressCallback, bool isComplete, CancellationToken cancel)
        => Task.CompletedTask;

    /// <inheritdoc />
    public Task Test(CancellationToken cancellationToken)
        => SystemIO.IO_OS.DirectoryExists(new PathString(mountedPath)) ? Task.CompletedTask : throw new Exception($"The path {mountedPath} does not exist");

    /// <inheritdoc />
    public Task<Stream> OpenRead(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        return Task.FromResult<Stream>(SystemIO.IO_OS.FileOpenRead(new PathString(path)));
    }

    /// <inheritdoc />
    public async Task<Stream> OpenReadWrite(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.File, cancel).ConfigureAwait(false);
        return StaysInsideTarget
            ? OpenInsideTarget(path, FileAccess.ReadWrite, false, out _)
            : SystemIO.IO_OS.FileOpenReadWrite(new PathString(path));
    }

    /// <inheritdoc />
    public async Task<Stream> OpenWrite(string path, CancellationToken cancel)
    {
        VerifyPath(path);
        await VerifyNoLinkInPlaceOfEntry(path, WrittenEntry.File, cancel).ConfigureAwait(false);
        return StaysInsideTarget
            ? OpenInsideTarget(path, FileAccess.Write, false, out _)
            : SystemIO.IO_OS.FileOpenWrite(new PathString(path));
    }

    /// <summary>
    /// The number of links that are followed from one file to the next before giving up
    /// </summary>
    private const int MaxFileLinks = 40;

    /// <summary>
    /// Whether what is written has to stay inside <see cref="TargetDestination"/>
    /// </summary>
    private bool StaysInsideTarget => !allowRestoreOutsideTargetDirectory && !string.IsNullOrWhiteSpace(TargetDestination);

    /// <summary>
    /// Opens the folder a path is in, and checks the open folder to be inside the target folder.
    /// <see cref="VerifyPath"/> checks the path, and a folder in the path can be replaced by a
    /// link after that. What is done through the open folder is done in the folder that was checked.
    /// </summary>
    /// <param name="path">The path of an entry in the folder</param>
    /// <returns>The open folder</returns>
    private ContainedFolder OpenContainingFolder(string path)
    {
        var parent = Path.GetDirectoryName(path);
        var folder = string.IsNullOrEmpty(parent) ? null : ContainedFolder.TryOpen(parent, TargetDestination);
        return folder ?? throw new UserInformationException($"Path traversal detected: {path} resolves outside {TargetDestination}", "RestorePathTraversal");
    }

    /// <summary>
    /// Opens a file for writing through its folder, which is checked to be inside the target folder
    /// </summary>
    /// <param name="path">The path of the file</param>
    /// <param name="access">Write, or read and write</param>
    /// <param name="ownerOnly"><c>true</c> to limit the file to its owner</param>
    /// <param name="limitError">The reason the file is not limited to its owner, when that was asked for</param>
    /// <returns>The stream</returns>
    private FileStream OpenInsideTarget(string path, FileAccess access, bool ownerOnly, out Exception? limitError)
    {
        var current = path;
        for (var i = 0; i < MaxFileLinks; i++)
        {
            using (var folder = OpenContainingFolder(current))
            {
                var stream = folder.OpenFile(Path.GetFileName(current), access, ownerOnly, out limitError);
                if (stream != null)
                    return stream;
            }

            // The file is a link. It is followed one step at a time, so the folder
            // of each file on the way is checked as the folder of the first one is.
            if (!SystemIO.IO_OS.IsSymlink(current))
                break;
            var target = SystemIO.IO_OS.GetSymlinkTarget(new PathString(current));
            if (string.IsNullOrEmpty(target))
                break;
            // Not Path.GetFullPath, which on Windows removes the dots and spaces a name ends with
            current = SystemIO.IO_OS.PathGetFullPath(Path.Combine(Path.GetDirectoryName(current) ?? "", target));
        }

        throw new UserInformationException($"Path traversal detected: {path} resolves outside {TargetDestination}", "RestorePathTraversal");
    }

    /// <summary>
    /// Verifies that the path is not written through a symbolic link, or a junction, that is in the
    /// place of something the backup holds as a folder or a file. A restore to the original location
    /// has no target folder to stay inside, so <see cref="VerifyPath"/> does not look at it. Where
    /// others can write, a folder can be swapped for a link after the backup, and the restore would
    /// then write its files where the link points, with its own rights.
    /// A link is written through when the backup holds a link in that place, as for a source that is
    /// itself a link, and when the backup holds nothing there, as for a link above the folders that
    /// were backed up, such as <c>/var</c> on macOS.
    /// Each part is looked at just before the write, and not kept from an earlier look, but a link
    /// that is put in place between the look and the write is still followed.
    /// </summary>
    /// <param name="path">The path that is to be written.</param>
    /// <param name="entry">What the last part of the path is to be.</param>
    /// <param name="cancel">The cancellation token.</param>
    /// <returns>A task that completes when the path is verified.</returns>
    private async Task VerifyNoLinkInPlaceOfEntry(string path, WrittenEntry entry, CancellationToken cancel)
    {
        var lookup = m_entryLookup;
        if (lookup == null || allowRestoreThroughSymlinks || !string.IsNullOrWhiteSpace(TargetDestination))
            return;

        var rootLength = Path.GetPathRoot(path)?.Length ?? 0;
        var end = path.Length;
        while (end > rootLength && IsSeparator(path[end - 1]))
            end--;

        for (var i = rootLength + 1; i <= end; i++)
        {
            var isLast = i == end;
            if (!isLast && (!IsSeparator(path[i]) || IsSeparator(path[i - 1])))
                continue;
            if (isLast && entry == WrittenEntry.Replaced)
                break;

            var part = path.Substring(0, i);
            FileAttributes attributes;
            try
            {
                attributes = SystemIO.IO_OS.GetFileAttributes(new PathString(part));
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // Nothing is there, so there is nothing below it either
                return;
            }

            if (!SystemIO.IO_OS.IsSymlink(part, attributes))
                continue;

            var isFolder = !isLast || entry == WrittenEntry.Folder;
            var entryPath = isFolder ? part + DIRSEP : part;
            if (!m_linkEntryKinds.TryGetValue(entryPath, out var kind))
                m_linkEntryKinds[entryPath] = kind = await lookup(entryPath, cancel).ConfigureAwait(false);

            // A file is only written to a path the restore gave it, so a link there that is
            // not in the backup was put there by someone else
            if (kind == RestoreEntryKind.Symlink || (isFolder && kind == RestoreEntryKind.NotInBackup))
                continue;

            throw new UserInformationException(
                $"Not writing \"{path}\", because \"{part}\" is a symbolic link and the backup has {(kind == RestoreEntryKind.Folder ? "a folder" : kind == RestoreEntryKind.File ? "a file" : "no link")} in that place. Remove the link, or restore to another folder. To write through such links, set --allow-restore-through-symlinks",
                "RestoreLinkInPlaceOfEntry");
        }
    }

    /// <summary>
    /// Whether the character separates the parts of a path
    /// </summary>
    /// <param name="c">The character.</param>
    /// <returns><c>true</c> if the character is a directory separator.</returns>
    private static bool IsSeparator(char c)
        => c == Path.DirectorySeparatorChar || c == Path.AltDirectorySeparatorChar;

    /// <summary>
    /// Whether the target of a link goes to a parent folder after it has gone into a named folder.
    /// Where such a target leads depends on whether the named folder is a link, which is not known
    /// until everything is restored.
    /// </summary>
    /// <param name="linkTarget">The target, as it is written to the link.</param>
    /// <returns><c>true</c> if a parent segment follows a name.</returns>
    private static bool HasParentSegmentAfterName(string linkTarget)
    {
        var hasName = false;
        foreach (var segment in linkTarget.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment == "..")
            {
                if (hasName)
                    return true;
            }
            else if (segment.Length > 0 && segment != ".")
                hasName = true;
        }

        return false;
    }

    /// <summary>
    /// Verify that the given path is within the target destination.
    /// </summary>
    /// <param name="path">The path to verify.</param>
    private void VerifyPath(string path)
    {
        if (allowRestoreOutsideTargetDirectory || string.IsNullOrWhiteSpace(TargetDestination))
            return;

        if (!Util.IsPathInsideTarget(path, TargetDestination))
            throw new UserInformationException($"Path traversal detected: {path} resolves outside {TargetDestination}", "RestorePathTraversal");
    }

    /// <inheritdoc />
    public async Task<bool> WriteMetadata(string path, Dictionary<string, string?> metadata, bool restoreSymlinkMetadata, bool restorePermissions, bool hasRestoredEntriesBelow, CancellationToken cancel)
    {
        VerifyPath(path);

        // A link that is restored takes the place of what is there. Anything else has its
        // metadata set through a link in its place, which would set it on what the link points to
        var written = metadata.TryGetValue("CoreSymlinkTarget", out var linkTarget) && !string.IsNullOrWhiteSpace(linkTarget)
            ? WrittenEntry.Replaced
            : path.EndsWith(DIRSEP, StringComparison.Ordinal) ? WrittenEntry.Folder : WrittenEntry.File;
        await VerifyNoLinkInPlaceOfEntry(path, written, cancel).ConfigureAwait(false);

        return await WriteVerifiedMetadata(path, metadata, restoreSymlinkMetadata, restorePermissions, hasRestoredEntriesBelow).ConfigureAwait(false);
    }

    /// <summary>
    /// Restores metadata to a path that is verified
    /// </summary>
    /// <param name="path">The path to restore to</param>
    /// <param name="metadata">The metadata to restore</param>
    /// <param name="restoreSymlinkMetadata">Whether to restore symlink metadata</param>
    /// <param name="restorePermissions">Whether to restore permissions</param>
    /// <param name="hasRestoredEntriesBelow">Whether the path is a symbolic link to a folder with other entries restored below it by this restore</param>
    /// <returns><c>true</c> if the metadata was restored, <c>false</c> otherwise</returns>
    private Task<bool> WriteVerifiedMetadata(string path, Dictionary<string, string?> metadata, bool restoreSymlinkMetadata, bool restorePermissions, bool hasRestoredEntriesBelow)
    {
        var wrote_something = false;

        var isDirTarget = path.EndsWith(DIRSEP, StringComparison.Ordinal);
        var targetpath = isDirTarget ? path.Substring(0, path.Length - 1) : path;

        // Make the symlink first, otherwise we cannot apply metadata to it
        if (metadata.TryGetValue("CoreSymlinkTarget", out var k) && !string.IsNullOrWhiteSpace(k))
        {
            if (!allowRestoreOutsideTargetDirectory && !string.IsNullOrWhiteSpace(TargetDestination))
            {
                // A folder link's path ends in a separator, which would make the link its own parent
                var fullPath = Path.GetFullPath(targetpath);
                var parent = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    // The link ends up in the folder that the parent leads to, so a relative target starts there
                    var target = Path.GetFullPath(Path.Combine(Util.ResolveAllLinks(parent), k));

                    if (HasParentSegmentAfterName(k) || !Util.IsPathInsideTarget(target, TargetDestination))
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "SymlinkTargetOutside", null, "Skipping creation of symlink {0} -> {1} because it does not point to a fixed place inside the restore target", path, k);
                        return Task.FromResult(false);
                    }
                }
            }

            // Check if the target exists, and overwrite it if that loses nothing. A link
            // that is there already is replaced. Anything else is data: a file is replaced
            // only with --overwrite and otherwise kept, and a folder only when it is empty,
            // as a restore does not remove files that are not in the backup.
            var isFile = SystemIO.IO_OS.FileExists(new PathString(targetpath));
            var isFolder = !isFile && SystemIO.IO_OS.DirectoryExists(new PathString(targetpath));
            var isLink = (isFile || isFolder) && SystemIO.IO_OS.IsSymlink(targetpath);

            // A junction is made as a junction, not as a symbolic link. Elsewhere there are
            // no junctions, so it is made as a symbolic link, as before.
            var makeJunction = OperatingSystem.IsWindows() && isDirTarget
                && metadata.TryGetValue("CoreSymlinkType", out var kind) && kind == "junction";
            var isRightKind = !OperatingSystem.IsWindows() || !isLink
                || new SystemIOWindows().IsJunction(targetpath) == makeJunction;

            // A link that is there already and points where it should is left as it is.
            // Making it again would leave its path missing for a moment, and anything that is
            // restored below it at that moment, such as the files of a source that is itself
            // a link, would fail.
            if (isLink && isRightKind && string.Equals(SystemIO.IO_OS.GetSymlinkTarget(new PathString(targetpath)), k, StringComparison.Ordinal))
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "SymlinkAlreadyInPlace", "The symbolic link {0} -> {1} is already in place", path, k);
            }
            else
            {
                if (isFile || isFolder)
                {
                    if (!isLink && isFolder && SystemIO.IO_OS.EnumerateFileSystemEntries(new PathString(targetpath)).Any())
                    {
                        // When this restore put entries below the link, the folder holds what was
                        // restored, as when the link's target is not on this machine. That is the
                        // outcome of the restore rather than something in its way.
                        if (hasRestoredEntriesBelow)
                            Logging.Log.WriteInformationMessage(LOGTAG, "SymlinkRestoredAsFolder", "Not making the symbolic link {0} -> {1}, because the entries below it were restored into a folder in its place", path, k);
                        else
                            Logging.Log.WriteWarningMessage(LOGTAG, "SymlinkPlaceTakenByFolder", null, "Not restoring the symbolic link {0} -> {1}, because a folder with files in it is in its place", path, k);
                        return Task.FromResult(false);
                    }

                    if (!isLink && isFile && !overwrite)
                    {
                        Logging.Log.WriteWarningMessage(LOGTAG, "SymlinkPlaceTakenByFile", null, "Not restoring the symbolic link {0} -> {1}, because a file is in its place. Set --overwrite to replace the file", path, k);
                        return Task.FromResult(false);
                    }

                    if (isFile)
                    {
                        // On Windows a read-only file cannot be deleted, so --overwrite could
                        // not put the link in its place
                        if (!isLink && OperatingSystem.IsWindows())
                        {
                            var attributes = SystemIO.IO_OS.GetFileAttributes(new PathString(targetpath));
                            if (attributes.HasFlag(FileAttributes.ReadOnly))
                                SystemIO.IO_OS.SetFileAttributes(new PathString(targetpath), attributes & ~FileAttributes.ReadOnly);
                        }
                        SystemIO.IO_OS.FileDelete(new PathString(targetpath));
                    }
                    else
                        SystemIO.IO_OS.DirectoryDelete(new PathString(targetpath), true);
                }
                if (makeJunction && OperatingSystem.IsWindows())
                    new SystemIOWindows().CreateJunction(targetpath, k);
                else
                    SystemIO.IO_OS.CreateSymlink(new PathString(targetpath), new PathString(k), isDirTarget);
                wrote_something = true;
            }
        }
        // If the target is a folder, make sure we create it first
        else if (isDirTarget && !SystemIO.IO_OS.DirectoryExists(new PathString(targetpath)))
            SystemIO.IO_OS.DirectoryCreate(new PathString(targetpath));

        // Do not apply metadata to symlinks unless --restore-symlink-metadata is set. What is applied is set on
        // the link itself; outside Windows the permissions and the file attributes of a link are skipped,
        // as chmod would change the file or folder the link points to
        if (!restoreSymlinkMetadata && SystemIO.IO_OS.IsSymlink(targetpath))
        {
            // The owner is set with lchown, which does not follow the link, so it is restored with the permissions alone
            if (restorePermissions && !OperatingSystem.IsWindows())
            {
                var owner = metadata
                    .Where(x => x.Value != null && (x.Key == "unix:uid-gid-perm" || x.Key == "unix:owner-name" || x.Key == "unix:group-name"))
                    .ToDictionary(x => x.Key, x => x.Value!);
                if (owner.Count > 0)
                    SystemIO.IO_OS.SetMetadata(new PathString(path), owner, restorePermissions);
            }

            Logging.Log.WriteVerboseMessage(LOGTAG, "no-symlink-metadata-restored", "Not applying metadata to symlink: {0}", targetpath);
            return Task.FromResult(wrote_something);
        }

        // A file that was written under another name is still limited to the current user. With
        // permissions in the backup it stays so until they are applied below, and is tracked
        // until then, so it gets the permissions of a new file if they cannot be applied.
        // Without them it gets those of a new file here, before the attributes, as the
        // read-only attribute is a permission outside Windows.
        var permissionsFollow = !isDirTarget && restorePermissions && HasStoredPermissions(metadata);
        if (!isDirTarget && !permissionsFollow)
            ReleaseOwnerOnlyFile(targetpath);

        // The read-only attribute prevents setting timestamps on files on Windows
        var clearedReadOnly = false;
        if (!isDirTarget && OperatingSystem.IsWindows())
        {
            try
            {
                var currentAttr = SystemIO.IO_OS.GetFileAttributes(new PathString(targetpath));
                if (currentAttr.HasFlag(FileAttributes.ReadOnly))
                {
                    SystemIO.IO_OS.SetFileAttributes(new PathString(targetpath), currentAttr & ~FileAttributes.ReadOnly);
                    clearedReadOnly = true;
                }
            }
            catch (Exception ex)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "ClearReadOnlyBeforeMetadataFailed", ex, "Failed to clear read-only attribute before applying metadata to: {0}", targetpath);
            }
        }

        // Applies the stored permissions/ACLs. On some platforms (notably Windows) the current
        // DACL on the restored entry may deny the write access needed to set timestamps, e.g. when
        // the parent directory has a protected ACL without inheritable entries, so the freshly
        // created child inherits no rights. Restoring the stored permissions grants the correct
        // access again. This is invoked lazily as a fallback if a timestamp write is denied.
        var permissionsApplied = false;
        void ApplyStoredPermissions()
        {
            if (permissionsApplied)
                return;
            // The values are passed as they are, as before
            SystemIO.IO_OS.SetMetadata(new PathString(path), metadata!, restorePermissions);
            permissionsApplied = true;
            if (permissionsFollow)
                m_ownerOnlyFiles.TryRemove(targetpath, out _);
        }

        // Sets a timestamp, retrying once after applying the stored permissions if access is denied.
        void SetTimestampWithRetry(Action apply)
        {
            try
            {
                apply();
            }
            catch (UnauthorizedAccessException) when (!permissionsApplied)
            {
                Logging.Log.WriteVerboseMessage(LOGTAG, "TimestampAccessDenied", "Access denied setting timestamp on {0}, applying stored permissions and retrying", targetpath);
                ApplyStoredPermissions();
                apply();
            }
        }

        // A source that does not know a time, such as the creation time of a file on a remote
        // destination, stores it as zero. That is not a time the file system can hold.
        if (metadata.TryGetValue("CoreLastWritetime", out k) && long.TryParse(k, out var t) && t > 0)
        {
            var time = new DateTime(t, DateTimeKind.Utc);
            if (isDirTarget)
                SetTimestampWithRetry(() => SystemIO.IO_OS.DirectorySetLastWriteTimeUtc(new PathString(targetpath), time));
            else
                SetTimestampWithRetry(() => SystemIO.IO_OS.FileSetLastWriteTimeUtc(new PathString(targetpath), time));
        }

        if (metadata.TryGetValue("CoreCreatetime", out k) && long.TryParse(k, out t) && t > 0)
        {
            var time = new DateTime(t, DateTimeKind.Utc);
            if (isDirTarget)
                SetTimestampWithRetry(() => SystemIO.IO_OS.DirectorySetCreationTimeUtc(new PathString(targetpath), time));
            else
                SetTimestampWithRetry(() => SystemIO.IO_OS.FileSetCreationTimeUtc(new PathString(targetpath), time));
        }

        // Outside Windows the read-only attribute is set with chmod, which follows a symbolic link,
        // so the attributes of a link would be set on the file it points to.
        if (metadata.TryGetValue("CoreAttributes", out k) && Enum.TryParse<FileAttributes>(k, true, out var fa)
            && (OperatingSystem.IsWindows() || !SystemIO.IO_OS.IsSymlink(targetpath)))
        {
            // Apply the stored attributes, which also restores the read-only attribute if it was set.
            SystemIO.IO_OS.SetFileAttributes(new PathString(targetpath), fa);
        }
        else if (clearedReadOnly)
        {
            // No attributes were stored, but we cleared read-only above, so restore it.
            SystemIO.IO_OS.SetFileAttributes(new PathString(targetpath), SystemIO.IO_OS.GetFileAttributes(new PathString(targetpath)) | FileAttributes.ReadOnly);
        }

        // Apply permissions last (if not already applied by the timestamp fallback above) so the
        // final ACL state matches the backup.
        ApplyStoredPermissions();
        return Task.FromResult(wrote_something);
    }

    /// <inheritdoc />
    public IList<string> GetPriorityFiles()
    {
        // File-based restore doesn't have special priority files
        return Array.Empty<string>();
    }
}
