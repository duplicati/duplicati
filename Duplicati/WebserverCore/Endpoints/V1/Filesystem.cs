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
using Duplicati.Library.Common.IO;
using Duplicati.Library.Snapshots;
using Duplicati.Library.Utility;
using Duplicati.Server;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Exceptions;
using Microsoft.AspNetCore.Mvc;
using PathString = Duplicati.Library.Common.IO.PathString;

namespace Duplicati.WebserverCore.Endpoints.V1;

public class Filesystem : IEndpointV1
{
    private static string LOGTAG = Library.Logging.Log.LogTagFromType<Filesystem>();
    private record FilesystemInput(string path);
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/filesystem", ([FromServices] Server.Database.Connection connection, [FromQuery] bool? onlyFolders, [FromQuery] bool? showHidden, [FromBody] FilesystemInput input)
            => Execute(connection, input.path, onlyFolders ?? false, showHidden ?? false))
            .RequireAuthorization();

        group.MapPost("/filesystem/validate", ([FromBody] FilesystemInput input)
            => Validate(input.path))
            .RequireAuthorization();
    }

    private static string ExpandPath(string path)
    {
        if (string.IsNullOrEmpty(path))
            throw new BadRequestException("No path was found");

        path = SpecialFolders.ExpandEnvironmentVariables(path);

        if (!OperatingSystem.IsWindows() && !path.StartsWith("/", StringComparison.Ordinal))
            throw new BadRequestException("The path must start with a forward-slash");

        return path;
    }

    private static void Validate(string path)
    {

        try
        {
            path = ExpandPath(path);
            if (Path.IsPathRooted(path) && (Directory.Exists(path) || File.Exists(path)))
                return;
        }
        catch
        {
        }

        throw new NotFoundException("The path does not exist");
    }

    private static IReadOnlyDictionary<string, string?> GetApplicationSettings(Server.Database.Connection connection)
        => connection.Settings.GroupBy(x => x.Name.StartsWith("--") ? x.Name.Substring(2) : x.Name, x => x.Value).ToDictionary(x => x.Key, x=> x.FirstOrDefault());

    private static IEnumerable<Dto.TreeNodeDto> Execute(Server.Database.Connection connection, string path, bool onlyFolders, bool showHidden)
    {
        if (string.IsNullOrEmpty(path))
            throw new BadRequestException("No path was found");

        string? specialpath = null;
        string? specialtoken = null;
        string? pluginkey = null;

        if (path.StartsWith("%", StringComparison.Ordinal))
        {
            var ix = path.IndexOf("%", 1, StringComparison.Ordinal);
            if (ix > 0)
            {
                var tk = path.Substring(0, ix + 1);
                var node = SpecialFolders.Nodes.FirstOrDefault(x => x.id.Equals(tk, StringComparison.OrdinalIgnoreCase));
                if (node != null)
                {
                    specialpath = node.resolvedpath;
                    specialtoken = node.id;
                }
                else
                {
                    pluginkey = tk;
                }
            }
        }

        path = pluginkey == null ? ExpandPath(path) : path;

        try
        {
            if (path != "" && path != "/")
                path = Util.AppendDirSeparator(path);

            IEnumerable<Dto.TreeNodeDto> res;

            if (OperatingSystem.IsWindows() && (path.Equals("/") || path.Equals("")))
            {
                res = DriveInfo.GetDrives()
                        .Where(di =>
                            (di.DriveType == DriveType.Fixed || di.DriveType == DriveType.Network || di.DriveType == DriveType.Removable)
                            && di.IsReady // Only try to create TreeNode entries for drives who were ready 'now'
                        )
                        .Select(TryCreateTreeNodeForDrive) // This will try to create a TreeNode for selected drives
                        .WhereNotNull(); // This filters out such entries that could not be created
            }
            else if (pluginkey != null)
            {
                var plugin = FilesystemPlugins.KnownPlugins.GetPlugins(GetApplicationSettings(connection)).FirstOrDefault(x => x.RootName == pluginkey);
                if (plugin == null)
                {
                    Library.Logging.Log.WriteWarningMessage(LOGTAG, "NonExistingPlugin", null, $"Requested plugin key {pluginkey} which is not supported");
                    res = Enumerable.Empty<Dto.TreeNodeDto>();
                }
                else
                {
                    res = plugin.GetEntries(path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries));
                }
            }
            else if (OperatingSystem.IsWindows() && IsUncPathWithoutShare(path))
            {
                // The UI lists every parent of a path such as \\server\share\folder, but \\ and \\server\
                // are not folders and cannot be listed
                res = Enumerable.Empty<Dto.TreeNodeDto>();
            }
            else
            {
                res = ListFolderAsNodes(path, onlyFolders, showHidden);
            }

            if ((path.Equals("/") || path.Equals("")) && specialtoken == null)
            {
                // Prepend special folders
                res = SpecialFolders.ListedNodes
                    .Select(x => new Dto.TreeNodeDto()
                    {
                        id = x.id,
                        text = x.text,
                        iconCls = x.iconCls,
                        cls = "folder",
                        leaf = false,
                        hidden = false,
                        symlink = false,
                        temporary = false,
                        systemFile = false,
                        fileSize = -1,
                        resolvedpath = x.resolvedpath,
                        kind = x.kind,
                        check = false
                    })
                    // Add plugins for Hyper-V and MSSQL
                    .Concat(FilesystemPlugins.KnownPlugins.GetPlugins(GetApplicationSettings(connection))
                        .SelectMany(plugin => plugin.GetEntries(Array.Empty<string>())))
                    .Concat(res);
            }

            if (specialtoken != null && specialpath != null)
            {
                res = res.Select(x => new Dto.TreeNodeDto()
                {
                    id = specialtoken + x.id.Substring(specialpath.Length),
                    text = x.text,
                    iconCls = x.iconCls,
                    cls = x.cls,
                    leaf = x.leaf,
                    hidden = x.hidden,
                    symlink = x.symlink,
                    symlinkTarget = x.symlinkTarget,
                    temporary = x.temporary,
                    systemFile = x.systemFile,
                    fileSize = x.fileSize,
                    resolvedpath = x.id,
                    kind = x.kind,
                    check = false
                });
            }

            return res.ToList();
        }
        catch (UserReportedHttpException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new Exception($"Failed to process the path: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// Returns true if the path is a UNC path that stops before the share name, such as \\ or \\server\
    /// </summary>
    /// <param name="path">The Windows path to check</param>
    /// <returns>True if the path names no share</returns>
    public static bool IsUncPathWithoutShare(string path)
    {
        string rest;
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            rest = path.Substring(@"\\?\UNC\".Length);
        else if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return false;
        else if (path.StartsWith(@"\\", StringComparison.Ordinal))
            rest = path.Substring(2);
        else
            return false;

        return rest.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Length < 2;
    }

    /// <summary>
    /// Try to create a new TreeNode instance for the given DriveInfo instance.
    ///
    /// <remarks>
    /// If an exception occurs during creation (most likely the device became unavailable), a null is returned instead.
    /// </remarks>
    /// </summary>
    /// <param name="driveInfo">DriveInfo to try create a TreeNode for. Cannot be null.</param>
    /// <returns>A new TreeNode instance on success; null if an exception occurred during creation.</returns>
    private static Dto.TreeNodeDto? TryCreateTreeNodeForDrive(DriveInfo driveInfo)
    {
        if (driveInfo == null)
            throw new ArgumentNullException(nameof(driveInfo));

        try
        {
            // Try to create the TreeNode
            // This may still fail as the drive might become unavailable in the meanwhile
            return new Dto.TreeNodeDto()
            {
                id = driveInfo.RootDirectory.FullName,
                text =
                (
                    string.IsNullOrWhiteSpace(driveInfo.VolumeLabel)
                        ? driveInfo.RootDirectory.FullName.Replace('\\', ' ')
                        : driveInfo.VolumeLabel + " - " + driveInfo.RootDirectory.FullName.Replace('\\', ' ')
                    ) + "(" + driveInfo.DriveType + ")",
                iconCls = "x-tree-icon-drive",
                kind = driveInfo.DriveType switch
                {
                    DriveType.Network => "drive:network",
                    DriveType.Removable => "drive:removable",
                    _ => "drive"
                },
                cls = "folder",
                leaf = false,
                hidden = false,
                symlink = false,
                temporary = false,
                systemFile = false,
                fileSize = -1,
                resolvedpath = driveInfo.RootDirectory.FullName,
                check = false
            };
        }
        catch
        {
            // Drive became unavailable in the meanwhile or another exception occurred
            // Return a null as fall back
            return null;
        }
    }

    private static IEnumerable<Dto.TreeNodeDto> ListFolderAsNodes(string entrypath, bool skipFiles, bool showHidden)
    {
        //Helper function for finding out if a folder has sub elements
        Func<string, bool> hasSubElements = (p) => skipFiles ? SystemIO.IO_OS.EnumerateDirectories(new PathString(p)).Any() : SystemIO.IO_OS.EnumerateFileSystemEntries(new PathString(p)).Any();

        //Helper function for dealing with exceptions when accessing off-limits folders
        Func<string, bool> isEmptyFolder = (p) =>
        {
            try { return !hasSubElements(p); }
            catch { }
            return true;
        };

        //Helper function for dealing with exceptions when accessing off-limits folders
        Func<string, bool> canAccess = (p) =>
        {
            try { hasSubElements(p); return true; }
            catch { }
            return false;
        };

        Func<string, long> getFileSize = (p) =>
        {
            try { return new FileInfo(p).Length; }
            catch { }
            return -1;
        };

        List<string> entries;
        try
        {
            entries = SystemIO.IO_OS.EnumerateFileSystemEntries(new PathString(entrypath)).ToList();
        }
        catch (UnauthorizedAccessException)
        {
            // The folder may not be listed. The compatibility junctions in a Windows profile, such as
            // Cookies and Application Data, deny List folder to Everyone, so they cannot be expanded.
            // The listing of the parent already reports such a folder as locked
            throw new ForbiddenException($"Access to the folder is denied: {entrypath}");
        }

        foreach (var s in entries
            // Group directories first
            .OrderByDescending(f => SystemIO.IO_OS.GetFileAttributes(new PathString(f)) & FileAttributes.Directory)
            // Sort both groups (directories and files) alphabetically
            .ThenBy(f => f))
        {
            Dto.TreeNodeDto? tn = null;
            try
            {
                var attr = SystemIO.IO_OS.GetFileAttributes(new PathString(s));
                var isSymlink = SystemIO.IO_OS.IsSymlink(s, attr);
                var isFolder = attr.HasFlag(FileAttributes.Directory);
                var isFile = !isFolder;
                var isHidden = attr.HasFlag(FileAttributes.Hidden);
                bool isSystem = attr.HasFlag(FileAttributes.System);
                bool isTemporary = attr.HasFlag(FileAttributes.Temporary);
                long fileSize = -1;

                var accessible = isFile || canAccess(s);
                var isLeaf = isFile || !accessible || isEmptyFolder(s);

                var rawid = isFolder ? Util.AppendDirSeparator(s) : s;
                if (skipFiles && !isFolder)
                    continue;

                if (!showHidden && isHidden)
                    continue;

                if (isFile)
                {
                    fileSize = getFileSize(s);
                }

                tn = new Dto.TreeNodeDto()
                {
                    id = rawid,
                    text = SystemIO.IO_OS.PathGetFileName(s),
                    hidden = isHidden,
                    symlink = isSymlink,
                    temporary = isTemporary,
                    systemFile = isSystem,
                    fileSize = fileSize,
                    iconCls = isFolder ? (accessible ? (isSymlink ? "x-tree-icon-symlink" : "x-tree-icon-parent") : "x-tree-icon-locked") : "x-tree-icon-leaf",
                    // Symlinks are flagged by the symlink property instead
                    kind = accessible ? null : "locked",
                    leaf = isLeaf,
                    cls = isFolder ? "folder" : "file",
                    check = false,
                    // resolvedpath is the path of the entry when it is listed below a special folder
                    // such as %HOME%, and is not needed otherwise, so the link target has its own field
                    resolvedpath = null,
                    symlinkTarget = isSymlink ? SystemIO.IO_OS.GetSymlinkTarget(new PathString(s)) : null
                };
            }
            catch
            {
            }

            if (tn != null)
                yield return tn;
        }
    }
}
