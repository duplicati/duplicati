// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Duplicati.Proprietary.Office365;

public partial class RestoreProvider
{
    internal ChannelApiImpl ChannelApi => new ChannelApiImpl(_apiHelper);

    internal class ChannelApiImpl(APIHelper provider)
    {
        /// <summary>
        /// Gets the creation time of a channel.
        /// </summary>
        /// <param name="teamId">The id of the team</param>
        /// <param name="channelId">The id of the channel</param>
        /// <param name="ct">The cancellation token</param>
        /// <returns>The creation time, or <c>null</c> if Graph does not report one</returns>
        internal async Task<DateTimeOffset?> GetChannelCreatedDateTimeAsync(string teamId, string channelId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var team = Uri.EscapeDataString(teamId);
            var channel = Uri.EscapeDataString(channelId);

            var url = $"{baseUrl}/v1.0/teams/{team}/channels/{channel}?$select=id,createdDateTime";
            var item = await provider.GetGraphItemAsync<GraphChannel>(url, ct).ConfigureAwait(false);
            return item.CreatedDateTime;
        }

        /// <summary>
        /// Puts an existing channel into migration mode, so messages can be imported into it.
        /// </summary>
        /// <param name="teamId">The id of the team</param>
        /// <param name="channelId">The id of the channel</param>
        /// <param name="conversationCreationDateTime">The earliest time a message to import can have, which must be before the creation time of the channel; <c>null</c> to let Graph use the current time</param>
        /// <param name="ct">The cancellation token</param>
        internal async Task StartChannelMigrationAsync(string teamId, string channelId, DateTimeOffset? conversationCreationDateTime, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var team = Uri.EscapeDataString(teamId);
            var channel = Uri.EscapeDataString(channelId);

            // Beta-only
            var url = $"{baseUrl}/beta/teams/{team}/channels/{channel}/startMigration";

            // Without a time, Graph only accepts messages newer than the start of the migration
            var body = conversationCreationDateTime.HasValue
                ? JsonSerializer.Serialize(new Dictionary<string, string> { ["conversationCreationDateTime"] = conversationCreationDateTime.Value.UtcDateTime.ToString("o", CultureInfo.InvariantCulture) })
                : "{}";

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Content = new StringContent(body, Encoding.UTF8, "application/json");
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
                return;

            // Idempotency: treat "already in migration mode" as success.
            if (resp.StatusCode == System.Net.HttpStatusCode.BadRequest)
            {
                string bodyText = "";
                try { bodyText = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch { /* ignore */ }

                if (bodyText.IndexOf("already in migration mode", StringComparison.OrdinalIgnoreCase) >= 0)
                    return;
            }

            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);
        }

        internal async Task CompleteChannelMigrationAsync(string teamId, string channelId, CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var team = Uri.EscapeDataString(teamId);
            var channel = Uri.EscapeDataString(channelId);

            // v1.0 supported action
            var url = $"{baseUrl}/v1.0/teams/{team}/channels/{channel}/completeMigration";

            async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url));
                req.Headers.Authorization = await provider.GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
                req.Content = new StringContent("{}", Encoding.UTF8, "application/json");
                return req;
            }

            using var resp = await provider.SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
            await APIHelper.EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);
        }

        internal async Task<GraphChannel?> GetChannelByNameAsync(
            string groupId,
            string channelName,
            CancellationToken ct)
        {
            var baseUrl = provider.GraphBaseUrl.TrimEnd('/');
            var team = Uri.EscapeDataString(groupId);

            // Channels do NOT support $filter reliably on displayName,
            // so enumerate and match client-side.
            var url = $"{baseUrl}/v1.0/teams/{team}/channels";

            await foreach (var channel in provider.GetAllGraphItemsAsync<GraphChannel>(url, ct))
            {
                if (string.Equals(channel.DisplayName, channelName, StringComparison.OrdinalIgnoreCase))
                    return channel;
            }

            return null;
        }
    }
}
