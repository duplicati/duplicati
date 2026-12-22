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

using System.Runtime.CompilerServices;
using System.Text;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;

namespace Duplicati.Library.SourceProvider.Builtin.IMAP;

/// <summary>
/// A source provider that backs up the messages of an IMAP mailbox.
/// <para>
/// Each folder of the mailbox becomes a folder below the mountpoint, following the hierarchy the
/// server gives, and each message a file named <c>&lt;uid&gt;.eml</c> with the message exactly as
/// the server stores it. The folders and messages are listed when the backup starts, and each
/// message is read when the backup reads its file. The folders are opened read-only, so the
/// flags of the messages, such as read or unread, do not change.
/// </para>
/// <para>
/// A folder name is escaped where it holds a character a file name cannot have, the same on every
/// operating system, so the paths do not change with the machine that runs the backup.
/// </para>
/// </summary>
public sealed class ImapSourceProvider : ISourceProviderModule
{
    /// <summary>The prefix of the metadata keys</summary>
    public const string MetadataPrefix = "imap:";
    /// <summary>The metadata key with the server name, on the root</summary>
    public const string MetadataHost = MetadataPrefix + "Host";
    /// <summary>The metadata key with the full name of the folder on the server</summary>
    public const string MetadataFolder = MetadataPrefix + "Folder";
    /// <summary>The metadata key with the UIDVALIDITY of a folder</summary>
    public const string MetadataUidValidity = MetadataPrefix + "UidValidity";
    /// <summary>The metadata key with the unique id of a message</summary>
    public const string MetadataUid = MetadataPrefix + "Uid";
    /// <summary>The file extension of a message</summary>
    public const string MessageExtension = ".eml";

    private readonly string m_url;
    private readonly string m_mountPoint;
    private readonly Dictionary<string, string?> m_rawOptions;
    private readonly Func<ImapOptions, IImapSession> m_sessionFactory;
    private IImapSession? m_session;
    private ImapSourceEntry? m_root;
    private Dictionary<string, ImapSourceEntry> m_entries = new(StringComparer.Ordinal);

    /// <summary>
    /// Creates the provider for listing its options
    /// </summary>
    public ImapSourceProvider()
        : this(string.Empty, string.Empty, [])
    {
    }

    /// <summary>
    /// Creates the provider for a source
    /// </summary>
    /// <param name="url">The source URL; its options are already among <paramref name="options"/></param>
    /// <param name="mountPoint">The path the mailbox is placed at in the backup</param>
    /// <param name="options">The backup options, with those of the URL</param>
    public ImapSourceProvider(string url, string mountPoint, Dictionary<string, string?> options)
        : this(url, mountPoint, options, x => new MailKitImapSession(x))
    {
    }

    /// <summary>
    /// Creates the provider with a given way to reach the server
    /// </summary>
    /// <param name="url">The source URL</param>
    /// <param name="mountPoint">The path the mailbox is placed at in the backup</param>
    /// <param name="options">The backup options, with those of the URL</param>
    /// <param name="sessionFactory">Creates the session that talks to the server</param>
    internal ImapSourceProvider(string url, string mountPoint, Dictionary<string, string?> options, Func<ImapOptions, IImapSession> sessionFactory)
    {
        m_url = url;
        m_mountPoint = mountPoint;
        m_rawOptions = options;
        m_sessionFactory = sessionFactory;
    }

    /// <inheritdoc />
    public string Key => ImapOptions.Scheme;
    /// <inheritdoc />
    public string DisplayName => Strings.ImapSourceProvider.DisplayName;
    /// <inheritdoc />
    public string Description => Strings.ImapSourceProvider.Description;
    /// <inheritdoc />
    public IList<ICommandLineArgument> SupportedCommands => ImapOptions.SupportedCommands;
    /// <inheritdoc />
    public string MountedPath => m_mountPoint;
    /// <summary>
    /// The metadata is kept in the database, so a client can see what kind of source the
    /// backup holds without reading the remote volumes
    /// </summary>
    public bool NeedsStoredMetadata => true;
    /// <summary>
    /// Folder names on an IMAP server tell apart their casing (RFC 3501, 5.1), except INBOX
    /// </summary>
    public bool NeedsCaseSensitiveFilters => true;

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        var options = ImapOptions.Parse(m_url, m_rawOptions);
        m_session?.Dispose();
        var session = m_session = m_sessionFactory(options);

        var started = DateTime.UtcNow;
        var folders = SelectFolders(await session.ListFoldersAsync(cancellationToken).ConfigureAwait(false), options.RootFolder);

        var contents = new Dictionary<string, ImapFolderContents>(StringComparer.Ordinal);
        foreach (var folder in folders.Where(x => x.Folder.CanSelect))
            contents[folder.Folder.FullName] = await session.ListMessagesAsync(folder.Folder.FullName, cancellationToken).ConfigureAwait(false);

        m_root = BuildTree(session, m_mountPoint, options.Host, folders, contents, started, out m_entries);
    }

    /// <summary>
    /// Picks the folders to back up and gives each the path segments it has below the mountpoint
    /// </summary>
    /// <param name="folders">All folders on the server</param>
    /// <param name="rootFolder">The folder to back up with the folders below it, or empty for all; levels may be separated with a slash</param>
    /// <returns>The folders, with their path segments; the root folder itself has none</returns>
    internal static List<(ImapFolderInfo Folder, string[] Segments)> SelectFolders(IReadOnlyList<ImapFolderInfo> folders, string rootFolder)
    {
        static string[] Split(ImapFolderInfo folder, string name)
            => name.Length == 0 ? [] : folder.Separator == '\0' ? [name] : name.Split(folder.Separator);

        if (string.IsNullOrEmpty(rootFolder))
            return folders.Select(x => (x, Split(x, x.FullName))).ToList();

        var result = new List<(ImapFolderInfo Folder, string[] Segments)>();
        foreach (var folder in folders)
        {
            // The URL separates the levels with a slash, which the server may write differently
            var root = folder.Separator == '\0' ? rootFolder : rootFolder.Replace('/', folder.Separator);
            if (string.Equals(folder.FullName, root, StringComparison.Ordinal))
                result.Add((folder, []));
            else if (folder.Separator != '\0' && folder.FullName.StartsWith(root + folder.Separator, StringComparison.Ordinal))
                result.Add((folder, Split(folder, folder.FullName.Substring(root.Length + 1))));
        }

        if (result.Count == 0)
            throw new UserInformationException(Strings.ImapSourceProvider.RootFolderNotFound(rootFolder), "ImapRootFolderNotFound");

        return result;
    }

    /// <summary>
    /// Builds the entries for the listed folders and messages
    /// </summary>
    /// <param name="session">The session the messages are read with</param>
    /// <param name="mountPoint">The path the mailbox is placed at</param>
    /// <param name="host">The server name, kept in the metadata of the root</param>
    /// <param name="folders">The folders, with their path segments</param>
    /// <param name="contents">The messages of each folder that can hold messages, by full name</param>
    /// <param name="listed">The time the listing started, used for the folders</param>
    /// <param name="entries">All entries, by path</param>
    /// <returns>The root entry</returns>
    internal static ImapSourceEntry BuildTree(IImapSession session, string mountPoint, string host, IReadOnlyList<(ImapFolderInfo Folder, string[] Segments)> folders, IReadOnlyDictionary<string, ImapFolderContents> contents, DateTime listed, out Dictionary<string, ImapSourceEntry> entries)
    {
        var all = new Dictionary<string, ImapSourceEntry>(StringComparer.Ordinal);
        var root = new ImapSourceEntry(session, Util.AppendDirSeparator(mountPoint), true, true, listed, 0, new() { [MetadataHost] = host }, null, 0, 0);
        all[root.Path] = root;

        ImapSourceEntry GetFolder(string[] segments)
        {
            var current = root;
            foreach (var segment in segments)
            {
                var path = Util.AppendDirSeparator(current.Path + EscapeName(segment));
                if (!all.TryGetValue(path, out var next))
                {
                    next = new ImapSourceEntry(session, path, true, false, listed, 0, [], null, 0, 0);
                    all[path] = next;
                    current.Children.Add(next);
                }

                current = next;
            }

            return current;
        }

        foreach (var (folder, segments) in folders)
        {
            var entry = GetFolder(segments);
            entry.Metadata[MetadataFolder] = folder.FullName;
            if (!contents.TryGetValue(folder.FullName, out var folderContents))
                continue;

            entry.Metadata[MetadataUidValidity] = folderContents.UidValidity.ToString();
            foreach (var message in folderContents.Messages)
            {
                var received = message.InternalDate?.UtcDateTime ?? listed;
                var file = new ImapSourceEntry(session, entry.Path + message.Uid + MessageExtension, false, false, received, message.Size,
                    new() { [MetadataUid] = message.Uid.ToString() }, folder.FullName, folderContents.UidValidity, message.Uid);
                all[file.Path] = file;
                entry.Children.Add(file);
            }
        }

        entries = all;
        return root;
    }

    /// <summary>
    /// The characters that are escaped in a folder name
    /// </summary>
    private const string EscapedCharacters = "%/\\:*?\"<>|";

    /// <summary>
    /// Escapes a folder name so it is a valid file name on every operating system. A character a
    /// file name cannot have, a percent sign, and a space or dot at the end become %XX of their
    /// UTF-8 bytes, and the names "." and ".." are escaped completely.
    /// </summary>
    /// <param name="name">The folder name</param>
    /// <returns>The escaped name</returns>
    internal static string EscapeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        var all = name is "." or "..";
        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var edge = (c == ' ' && i == 0) || ((c == ' ' || c == '.') && i == name.Length - 1);
            if (all || edge || char.IsControl(c) || EscapedCharacters.Contains(c))
                foreach (var b in Encoding.UTF8.GetBytes(c.ToString()))
                    sb.Append('%').Append(b.ToString("X2"));
            else
                sb.Append(c);
        }

        return sb.Length == 0 ? "%00" : sb.ToString();
    }

    /// <inheritdoc />
    public async Task TestAsync(CancellationToken cancellationToken)
    {
        var options = ImapOptions.Parse(m_url, m_rawOptions);
        using var session = m_sessionFactory(options);
        SelectFolders(await session.ListFoldersAsync(cancellationToken).ConfigureAwait(false), options.RootFolder);
    }

    /// <inheritdoc />
    public async IAsyncEnumerable<ISourceProviderEntry> EnumerateAsync([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        yield return m_root ?? throw new InvalidOperationException("The provider is not initialized");
    }

    /// <inheritdoc />
    public Task<ISourceProviderEntry?> GetEntryAsync(string path, bool isFolder, CancellationToken cancellationToken)
    {
        var wanted = isFolder ? Util.AppendDirSeparator(path) : path;
        return Task.FromResult<ISourceProviderEntry?>(m_entries.TryGetValue(wanted, out var entry) && entry.IsFolder == isFolder ? entry : null);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        m_session?.Dispose();
        m_session = null;
    }
}

/// <summary>
/// A folder or message of an <see cref="ImapSourceProvider"/>
/// </summary>
public sealed class ImapSourceEntry : ISourceProviderEntry
{
    private readonly IImapSession m_session;
    private readonly string? m_folder;
    private readonly uint m_uidValidity;
    private readonly uint m_uid;

    /// <summary>
    /// Creates an entry
    /// </summary>
    /// <param name="session">The session messages are read with</param>
    /// <param name="path">The path of the entry; a folder ends with a separator</param>
    /// <param name="isFolder">True for a folder</param>
    /// <param name="isRoot">True for the mountpoint</param>
    /// <param name="time">The time of the entry: when the message was received, or when the folders were listed</param>
    /// <param name="size">The size of a message</param>
    /// <param name="metadata">The metadata of the entry</param>
    /// <param name="folder">The full name of the folder of a message</param>
    /// <param name="uidValidity">The UIDVALIDITY the message was listed with</param>
    /// <param name="uid">The unique id of a message</param>
    internal ImapSourceEntry(IImapSession session, string path, bool isFolder, bool isRoot, DateTime time, long size, Dictionary<string, string?> metadata, string? folder, uint uidValidity, uint uid)
    {
        m_session = session;
        Path = path;
        IsFolder = isFolder;
        IsRootEntry = isRoot;
        CreatedUtc = LastModificationUtc = time;
        Size = isFolder ? 0 : size;
        Metadata = metadata;
        m_folder = folder;
        m_uidValidity = uidValidity;
        m_uid = uid;
    }

    /// <summary>The entries in a folder</summary>
    internal List<ImapSourceEntry> Children { get; } = [];
    /// <summary>The metadata of the entry</summary>
    internal Dictionary<string, string?> Metadata { get; }

    /// <inheritdoc />
    public bool IsFolder { get; }
    /// <inheritdoc />
    public bool IsMetaEntry => false;
    /// <inheritdoc />
    public bool IsRootEntry { get; }
    /// <inheritdoc />
    public DateTime CreatedUtc { get; }
    /// <inheritdoc />
    public DateTime LastModificationUtc { get; }
    /// <inheritdoc />
    public string Path { get; }
    /// <inheritdoc />
    public long Size { get; }
    /// <inheritdoc />
    public bool IsSymlink => false;
    /// <inheritdoc />
    public string? SymlinkTarget => null;
    /// <inheritdoc />
    public FileAttributes Attributes => IsFolder ? FileAttributes.Directory : FileAttributes.Normal;
    /// <inheritdoc />
    public bool IsSpecialFile => false;
    /// <inheritdoc />
    public bool IsCharacterDevice => false;
    /// <inheritdoc />
    public bool IsAlternateStream => false;
    /// <inheritdoc />
    public string? HardlinkTargetId => null;

    /// <inheritdoc />
    public Task<Stream> OpenRead(CancellationToken cancellationToken)
    {
        if (IsFolder || m_folder == null)
            throw new InvalidOperationException("A folder cannot be read");

        return m_session.OpenMessageAsync(m_folder, m_uidValidity, m_uid, cancellationToken);
    }

    /// <inheritdoc />
    public Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(new Dictionary<string, string?>(Metadata));

    /// <inheritdoc />
    public Task<bool> FileExists(string filename, CancellationToken cancellationToken)
        => Task.FromResult(Children.Any(x => !x.IsFolder && string.Equals(System.IO.Path.GetFileName(x.Path), filename, StringComparison.Ordinal)));

    /// <inheritdoc />
    public async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await Task.CompletedTask;
        foreach (var child in Children)
            yield return child;
    }
}
