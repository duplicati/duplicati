// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Runtime.CompilerServices;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;

namespace Duplicati.Proprietary.Office365.SourceItems;

internal class ChatEntriesSourceEntry(SourceProvider provider, string path, GraphChat chat, ChatEntryType type)
    : MetaEntryBase(Util.AppendDirSeparator(SystemIO.IO_OS.PathCombine(path, type.ToString().ToLowerInvariant())), null, null)
{
    public override async IAsyncEnumerable<ISourceProviderEntry> Enumerate([EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (type == ChatEntryType.Message)
        {
            await foreach (var message in DescribeChatOnFailure(provider.ChatApi.ListChatMessagesAsync(chat.Id, cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                if (cancellationToken.IsCancellationRequested)
                    yield break;

                yield return new ChatMessageSourceEntry(provider, this.Path, chat, message);
            }
        }
        else if (type == ChatEntryType.Member)
        {
            await foreach (var member in DescribeChatOnFailure(provider.ChatApi.ListChatMembersAsync(chat.Id, cancellationToken), cancellationToken).ConfigureAwait(false))
            {
                if (cancellationToken.IsCancellationRequested)
                    yield break;

                yield return new StreamResourceEntryFunction(SystemIO.IO_OS.PathCombine(this.Path, member.Id + ".json"),
                    createdUtc: DateTime.UnixEpoch,
                    lastModificationUtc: DateTime.UnixEpoch,
                    size: -1,
                    streamFactory: async (ct) =>
                    {
                        var ms = new MemoryStream();
                        await System.Text.Json.JsonSerializer.SerializeAsync(ms, member, cancellationToken: ct).ConfigureAwait(false);
                        ms.Seek(0, SeekOrigin.Begin);
                        return ms;
                    },
                    minorMetadataFactory: (ct) => Task.FromResult(new Dictionary<string, string?>()
                    {
                        { "o365:v", "1" },
                        { "o365:Id", member.Id },
                        { "o365:Type", SourceItemType.ChatMember.ToString() },
                    }
                    .Where(kv => !string.IsNullOrEmpty(kv.Value))
                    .ToDictionary(kv => kv.Key, kv => kv.Value)));
            }
        }
        else
            throw new NotImplementedException();
    }

    /// <summary>
    /// Passes the items through, and if the listing is refused, rethrows the error with
    /// the chat's type and tenant so the failure can be understood from the log.
    /// </summary>
    /// <typeparam name="T">The item type</typeparam>
    /// <param name="items">The items to pass through</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The items</returns>
    private async IAsyncEnumerable<T> DescribeChatOnFailure<T>(IAsyncEnumerable<T> items, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var enumerator = items.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            try
            {
                if (!await enumerator.MoveNextAsync().ConfigureAwait(false))
                    yield break;
            }
            catch (HttpRequestException ex)
            {
                string? ownTenantId = null;
                try
                {
                    ownTenantId = await provider.ChatApi.GetOwnTenantIdAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception tenantEx) when (tenantEx is not OperationCanceledException)
                {
                    // The tenant id is only added to describe the failure
                }

                var described = $"chat type: {Describe(chat.ChatType)}, chat tenant: {Describe(chat.TenantId)}, own tenant: {Describe(ownTenantId)}";
                var enriched = new HttpRequestException($"{ex.Message} - {described}", ex, ex.StatusCode);
                foreach (var key in ex.Data.Keys)
                    enriched.Data[key] = ex.Data[key];
                throw enriched;
            }

            yield return enumerator.Current;
        }
    }

    /// <summary>
    /// Formats an optional value for a log message.
    /// </summary>
    /// <param name="value">The value</param>
    /// <returns>The value, or a marker if there is none</returns>
    private static string Describe(string? value)
        => string.IsNullOrWhiteSpace(value) ? "(none)" : value;

    public override Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
        => Task.FromResult(new Dictionary<string, string?>()
            {
                { "o365:v", "1" },
                { "o365:Id", chat.Id },
                { "o365:Type", type.ToString() },
            }
            .Where(kv => !string.IsNullOrEmpty(kv.Value))
            .ToDictionary(kv => kv.Key, kv => kv.Value));
}
