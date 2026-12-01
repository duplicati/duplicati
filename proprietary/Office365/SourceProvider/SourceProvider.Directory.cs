// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net;
using System.Text.Json;

namespace Duplicati.Proprietary.Office365;

partial class SourceProvider
{
    internal DirectoryApiImpl DirectoryApi => new DirectoryApiImpl(_apiHelper, _batchQueue);

    /// <summary>
    /// Reads the Microsoft Entra ID directory. The objects are read as they are returned,
    /// without a type per kind of object, so that a property Graph adds later is backed up
    /// without a change here.
    /// </summary>
    internal class DirectoryApiImpl(APIHelper provider, GraphBatchQueue batchQueue)
    {
        private string VersionRoot => $"{provider.GraphBaseUrl.TrimEnd('/')}/v1.0";

        /// <summary>
        /// Lists the objects of a collection.
        /// </summary>
        /// <param name="relativeUrl">The URL of the collection, relative to the API version root.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The objects.</returns>
        public IAsyncEnumerable<JsonElement> ListAsync(string relativeUrl, CancellationToken ct)
            => provider.GetAllGraphItemsAsync<JsonElement>(VersionRoot + relativeUrl, ct);

        /// <summary>
        /// Gets a single object.
        /// </summary>
        /// <param name="relativeUrl">The URL of the object, relative to the API version root.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The object.</returns>
        public Task<JsonElement> GetAsync(string relativeUrl, CancellationToken ct)
            => provider.GetGraphItemAsync<JsonElement>(VersionRoot + relativeUrl, ct);

        /// <summary>
        /// Reads a collection related to a directory object, such as the members of a group,
        /// sharing a batch request with the collections other readers ask for at the same time.
        /// </summary>
        /// <param name="relativeUrl">The URL of the collection, relative to the API version root.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The serialized collection.</returns>
        public async Task<Stream> GetRelationStreamAsync(string relativeUrl, CancellationToken ct)
            => new MemoryStream(DirectoryJson.SerializeCollection(await ListBatchedAsync(relativeUrl, ct).ConfigureAwait(false)));

        /// <summary>
        /// Lists the items of a collection, reading the first page through a batch request.
        /// </summary>
        /// <param name="relativeUrl">The URL of the collection, relative to the API version root.</param>
        /// <param name="ct">The cancellation token.</param>
        /// <returns>The items; empty if the collection does not exist.</returns>
        internal async Task<List<JsonElement>> ListBatchedAsync(string relativeUrl, CancellationToken ct)
        {
            var response = await batchQueue.GetAsync(relativeUrl, ct).ConfigureAwait(false);

            // A request the batch did not answer, or answered with an error that a retry may
            // clear, is sent on its own, where the retry handling applies
            if (response == null || response.Status == (int)HttpStatusCode.TooManyRequests || response.Status >= 500)
                return await ListDirectAsync(VersionRoot + relativeUrl, ct).ConfigureAwait(false);

            if (response.Status == (int)HttpStatusCode.NotFound)
                return [];

            if (response.Status >= 400)
                throw new HttpRequestException($"Request failed (HTTP {response.Status}) - Request URI: {VersionRoot + relativeUrl}", null, (HttpStatusCode)response.Status);

            var result = new List<JsonElement>();
            if (response.Body.ValueKind == JsonValueKind.Object && response.Body.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array)
                result.AddRange(value.EnumerateArray());

            // The pages after the first are read on their own
            var next = DirectoryJson.GetString(response.Body, "@odata.nextLink");
            if (next != null)
                result.AddRange(await ListDirectAsync(next, ct).ConfigureAwait(false));

            return result;
        }

        private async Task<List<JsonElement>> ListDirectAsync(string url, CancellationToken ct)
        {
            var result = new List<JsonElement>();
            try
            {
                await foreach (var item in provider.GetAllGraphItemsAsync<JsonElement>(url, ct).ConfigureAwait(false))
                    result.Add(item);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                // The object the collection belongs to is gone
            }
            return result;
        }
    }

    /// <summary>
    /// Determines whether a failed request is one that the service refused and will refuse
    /// again, such as a missing permission or a feature the tenant has no license for, as
    /// opposed to a failure that may pass. A directory collection that is refused is left
    /// out of the backup with a warning, and the rest of the directory is still backed up.
    /// </summary>
    /// <param name="ex">The exception to inspect.</param>
    /// <returns><c>true</c> if the request was refused; otherwise <c>false</c>.</returns>
    internal static bool IsRefusedRequest(Exception ex)
        => ex is HttpRequestException { StatusCode: not null } httpEx
            && (int)httpEx.StatusCode.Value is >= 400 and < 500
            && httpEx.StatusCode != HttpStatusCode.TooManyRequests
            && httpEx.StatusCode != HttpStatusCode.RequestTimeout;

    /// <summary>
    /// The Graph error code for a feature the licenses of the tenant do not include.
    /// </summary>
    private const string LICENSE_REQUIRED_ERROR_CODE = "AadPremiumLicenseRequired";

    /// <summary>
    /// Returns whether a request was refused because the tenant does not have the license
    /// for the feature, such as Microsoft Entra ID P2 for Privileged Identity Management.
    /// A tenant without the license has nothing of that kind to back up, and there is
    /// nothing to correct in the configuration of the backup.
    /// </summary>
    /// <param name="ex">The exception to inspect.</param>
    /// <returns><c>true</c> if the tenant lacks the license; otherwise <c>false</c>.</returns>
    internal static bool IsLicenseRequired(Exception ex)
    {
        if (!IsRefusedRequest(ex))
            return false;

        if (string.Equals(APIHelper.GetGraphErrorCode(ex), LICENSE_REQUIRED_ERROR_CODE, StringComparison.OrdinalIgnoreCase))
            return true;

        // Not every endpoint uses the error code, but they all name the license that is missing
        return ex.Message.Contains("tenant needs to have", StringComparison.OrdinalIgnoreCase)
            && ex.Message.Contains("license", StringComparison.OrdinalIgnoreCase);
    }
}
