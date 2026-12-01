// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;

namespace Duplicati.Proprietary.Office365.SourceItems;

/// <summary>
/// Helpers shared by the directory source entries.
/// </summary>
internal static class DirectoryEntryHelper
{
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(DirectoryEntryHelper));

    /// <summary>
    /// Creates a file entry whose content is already in memory.
    /// </summary>
    /// <param name="path">The path of the file.</param>
    /// <param name="createdUtc">The time the object was created.</param>
    /// <param name="content">The file content.</param>
    /// <param name="type">The item type.</param>
    /// <param name="id">The ID of the object the file belongs to.</param>
    /// <param name="name">The name shown for the file.</param>
    /// <returns>The file entry.</returns>
    public static ISourceProviderEntry ContentFile(string path, DateTime createdUtc, byte[] content, SourceItemType type, string id, string name)
        // The size is reported as unknown. A directory object has no modification time, so
        // the content has to be compared on every backup to find a change that keeps the size.
        => new StreamResourceEntryFunction(path,
            createdUtc: createdUtc,
            lastModificationUtc: DateTime.UnixEpoch,
            size: -1,
            streamFactory: _ => Task.FromResult<Stream>(new MemoryStream(content, writable: false)),
            minorMetadataFactory: _ => Task.FromResult(Metadata(type, id, name)));

    /// <summary>
    /// Builds the metadata of a directory entry.
    /// </summary>
    /// <param name="type">The item type.</param>
    /// <param name="id">The ID of the object, or of the object the entry belongs to.</param>
    /// <param name="name">The name shown for the entry.</param>
    /// <returns>The metadata.</returns>
    public static Dictionary<string, string?> Metadata(SourceItemType type, string id, string name)
        => new()
        {
            { "o365:v", "1" },
            { "o365:Id", id },
            { "o365:Type", type.ToString() },
            { "o365:Name", name },
        };

    /// <summary>
    /// Reports a collection that was refused, once per provider, as a warning unless the
    /// tenant lacks the license for it. The
    /// directory is enumerated twice during a backup, once to count the files.
    /// </summary>
    /// <param name="provider">The source provider.</param>
    /// <param name="name">The name of the collection.</param>
    /// <param name="ex">The failure.</param>
    public static void WarnNotReadable(SourceProvider provider, string name, Exception ex)
    {
        if (!provider.ShouldWarnOnce($"DirectoryCollectionNotReadable:{name}"))
            return;

        // A missing license is not something the backup can be configured out of, and a
        // warning would mark every backup of such a tenant
        if (SourceProvider.IsLicenseRequired(ex))
            Log.WriteInformationMessage(LOGTAG, "DirectoryCollectionNotLicensed", Strings.DirectoryCollectionNotLicensed(name, ex.Message));
        else
            Log.WriteWarningMessage(LOGTAG, "DirectoryCollectionNotReadable", ex, Strings.DirectoryCollectionNotReadable(name, ex.Message));
    }
}

/// <summary>
/// The folder that holds one collection of directory objects.
/// </summary>
internal class DirectoryCollectionSourceEntry(SourceProvider provider, string parentPath, DirectoryCollection collection)
    : MetaEntryBase(Util.AppendDirSeparator(SystemIO.IO_OS.PathCombine(parentPath, collection.FolderName)), null, null)
{
    public override Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(DirectoryEntryHelper.Metadata(SourceItemType.DirectoryCollection, collection.FolderName, collection.DisplayName));

    public override async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Graph paging is not guaranteed to be stable, so the same object can be returned
        // on more than one page
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var objects = EnumerationHelper.EndOnError(
            provider.DirectoryApi.ListAsync(collection.ListUrl, cancellationToken),
            SourceProvider.IsRefusedRequest,
            ex => DirectoryEntryHelper.WarnNotReadable(provider, collection.FolderName, ex),
            cancellationToken);

        await foreach (var obj in objects.ConfigureAwait(false))
        {
            if (cancellationToken.IsCancellationRequested)
                yield break;

            var id = DirectoryJson.GetString(obj, "id");
            if (id == null || !seenIds.Add(id))
                continue;

            var name = DirectoryJson.GetString(obj, "displayName") ?? DirectoryJson.GetString(obj, "userPrincipalName") ?? id;
            var createdUtc = obj.TryGetProperty("createdDateTime", out var created) && created.ValueKind == JsonValueKind.String && created.TryGetDateTimeOffset(out var createdValue)
                ? createdValue.UtcDateTime
                : DateTime.UnixEpoch;
            var content = DirectoryJson.Serialize(obj, collection.VolatileProperties);
            var fileId = GraphUtils.SanitizePathComponent(id);

            if (collection.ObjectFileName == null)
                yield return DirectoryEntryHelper.ContentFile(SystemIO.IO_OS.PathCombine(Path, fileId + ".json"), createdUtc, content, collection.ObjectType, id, name);
            else
                yield return new DirectoryObjectSourceEntry(provider, Path, collection, fileId, id, name, createdUtc, content);
        }
    }
}

/// <summary>
/// The folder that holds one directory object and the collections related to it.
/// </summary>
internal class DirectoryObjectSourceEntry(SourceProvider provider, string parentPath, DirectoryCollection collection, string folderName, string id, string name, DateTime createdUtc, byte[] content)
    : MetaEntryBase(Util.AppendDirSeparator(SystemIO.IO_OS.PathCombine(parentPath, folderName)), createdUtc, null)
{
    public override Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(DirectoryEntryHelper.Metadata(collection.ObjectFolderType, id, name));

    public override async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        yield return DirectoryEntryHelper.ContentFile(SystemIO.IO_OS.PathCombine(Path, collection.ObjectFileName!), createdUtc, content, collection.ObjectType, id, name);

        foreach (var relation in collection.Relations)
        {
            if (cancellationToken.IsCancellationRequested)
                yield break;

            // The related collection is read when the backup opens the file, so that
            // counting the files does not read it
            var url = relation.UrlTemplate.Replace("{id}", Uri.EscapeDataString(id));
            yield return new StreamResourceEntryFunction(SystemIO.IO_OS.PathCombine(Path, relation.FileName),
                createdUtc: DateTime.UnixEpoch,
                lastModificationUtc: DateTime.UnixEpoch,
                size: -1,
                streamFactory: ct => provider.DirectoryApi.GetRelationStreamAsync(url, ct),
                minorMetadataFactory: _ => Task.FromResult(DirectoryEntryHelper.Metadata(relation.Type, id, relation.FileName)));
        }
    }

    public override Task<bool> FileExists(string filename, CancellationToken cancellationToken)
        => Task.FromResult(filename == collection.ObjectFileName || collection.Relations.Any(x => x.FileName == filename));
}

/// <summary>
/// The folder that holds the tenant-wide policies, one file per policy.
/// </summary>
internal class DirectoryPoliciesSourceEntry(SourceProvider provider, string parentPath)
    : MetaEntryBase(Util.AppendDirSeparator(SystemIO.IO_OS.PathCombine(parentPath, DirectoryCollections.POLICIES_FOLDER_NAME)), null, null)
{
    private static readonly IReadOnlyCollection<string> NO_EXCLUDED_PROPERTIES = [];

    public override Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(DirectoryEntryHelper.Metadata(SourceItemType.DirectoryCollection, DirectoryCollections.POLICIES_FOLDER_NAME, "Policies"));

    public override async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        foreach (var policy in DirectoryCollections.Policies)
        {
            if (cancellationToken.IsCancellationRequested)
                yield break;

            // A policy is read here and not when its file is opened, so that one that is
            // refused is left out with a warning rather than failing as a file
            byte[]? content = null;
            try
            {
                content = policy.IsCollection
                    ? DirectoryJson.SerializeCollection(await provider.DirectoryApi.ListAsync(policy.Url, cancellationToken).ToListAsync(cancellationToken).ConfigureAwait(false))
                    : DirectoryJson.Serialize(await provider.DirectoryApi.GetAsync(policy.Url, cancellationToken).ConfigureAwait(false), NO_EXCLUDED_PROPERTIES);
            }
            catch (Exception ex) when (SourceProvider.IsRefusedRequest(ex))
            {
                DirectoryEntryHelper.WarnNotReadable(provider, $"{DirectoryCollections.POLICIES_FOLDER_NAME}/{policy.Name}", ex);
            }

            if (content != null)
                yield return DirectoryEntryHelper.ContentFile(SystemIO.IO_OS.PathCombine(Path, policy.Name + ".json"), DateTime.UnixEpoch, content, SourceItemType.DirectoryPolicy, policy.Name, policy.Name);
        }
    }
}
