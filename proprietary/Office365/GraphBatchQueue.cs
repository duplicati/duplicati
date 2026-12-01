// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Duplicati.Library.Logging;

namespace Duplicati.Proprietary.Office365;

/// <summary>
/// The response to a Graph JSON batch request.
/// </summary>
internal sealed class GraphBatchResult
{
    [JsonPropertyName("responses")]
    public List<GraphBatchResponse> Responses { get; set; } = [];
}

/// <summary>
/// The response to one of the requests in a Graph JSON batch request.
/// </summary>
internal sealed class GraphBatchResponse
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("status")]
    public int Status { get; set; }

    [JsonPropertyName("body")]
    public JsonElement Body { get; set; }
}

/// <summary>
/// Combines GET requests that are made one at a time, from the threads that read the
/// backup's files, into Graph JSON batch requests.
/// </summary>
/// <remarks>
/// The related items of a directory object, such as the members of a group, are read
/// when the backup opens the file that holds them, which is one request per file. A
/// request waits here for a short while, so that the requests the other readers make in
/// the meantime travel in the same batch. A request the batch could not answer is
/// reported as such, and the caller then sends it on its own, where the usual retry
/// handling applies.
/// </remarks>
/// <param name="api">The API helper to send the batches with.</param>
internal sealed class GraphBatchQueue(APIHelper api)
{
    private static readonly string LOGTAG = Log.LogTagFromType<GraphBatchQueue>();

    /// <summary>
    /// The number of requests Graph accepts in one batch.
    /// </summary>
    private const int MAX_BATCH_SIZE = 20;

    /// <summary>
    /// How long a request waits for others to share its batch.
    /// </summary>
    private static readonly TimeSpan LINGER = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// A request waiting to be sent.
    /// </summary>
    /// <param name="RelativeUrl">The URL, relative to the API version root.</param>
    /// <param name="Completion">The source that is completed with the response.</param>
    private sealed record Pending(string RelativeUrl, TaskCompletionSource<GraphBatchResponse?> Completion);

    private readonly object _lock = new();
    private List<Pending> _pending = [];
    private bool _flushScheduled;

    /// <summary>
    /// Set when a batch request failed as a whole, after which requests are no longer batched.
    /// </summary>
    private volatile bool _disabled;

    /// <summary>
    /// Sends a GET request as part of a batch.
    /// </summary>
    /// <param name="relativeUrl">The URL to get, relative to the API version root, such as <c>/groups/{id}/members</c>.</param>
    /// <param name="cancellationToken">The cancellation token.</param>
    /// <returns>The response, or <c>null</c> if the request was not sent and the caller has to send it on its own.</returns>
    public Task<GraphBatchResponse?> GetAsync(string relativeUrl, CancellationToken cancellationToken)
    {
        if (_disabled)
            return Task.FromResult<GraphBatchResponse?>(null);

        var pending = new Pending(relativeUrl, new TaskCompletionSource<GraphBatchResponse?>(TaskCreationOptions.RunContinuationsAsynchronously));
        List<Pending>? full = null;
        lock (_lock)
        {
            _pending.Add(pending);
            if (_pending.Count >= MAX_BATCH_SIZE)
            {
                full = _pending;
                _pending = [];
            }
            else if (!_flushScheduled)
            {
                _flushScheduled = true;
                _ = FlushAfterLingerAsync();
            }
        }

        if (full != null)
            _ = SendAsync(full);

        return pending.Completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Sends the waiting requests once the linger time has passed.
    /// </summary>
    private async Task FlushAfterLingerAsync()
    {
        await Task.Delay(LINGER).ConfigureAwait(false);

        List<Pending> batch;
        lock (_lock)
        {
            batch = _pending;
            _pending = [];
            _flushScheduled = false;
        }

        if (batch.Count > 0)
            await SendAsync(batch).ConfigureAwait(false);
    }

    /// <summary>
    /// Sends a batch and hands each request its response.
    /// </summary>
    /// <param name="batch">The requests to send.</param>
    private async Task SendAsync(List<Pending> batch)
    {
        try
        {
            // The batch is not tied to the cancellation token of any one of its requests;
            // it is bounded by the request timeout
            var responses = await api.SendGraphBatchAsync(batch.Select(x => x.RelativeUrl).ToList(), CancellationToken.None).ConfigureAwait(false);
            var byId = responses.ToDictionary(x => x.Id, StringComparer.Ordinal);
            for (var i = 0; i < batch.Count; i++)
                batch[i].Completion.TrySetResult(byId.GetValueOrDefault(i.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }
        catch (Exception ex)
        {
            // The requests are sent one by one instead, by their callers
            _disabled = true;
            Log.WriteVerboseMessage(LOGTAG, "GraphBatchFailed", ex, "A Graph batch request failed, the requests are sent one at a time from here on");
            foreach (var pending in batch)
                pending.Completion.TrySetResult(null);
        }
    }
}

partial class APIHelper
{
    /// <summary>
    /// Sends GET requests as one Graph JSON batch request.
    /// </summary>
    /// <param name="relativeUrls">The URLs to get, relative to the API version root; at most 20.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The responses, whose IDs are the indexes of the URLs.</returns>
    internal async Task<List<GraphBatchResponse>> SendGraphBatchAsync(IReadOnlyList<string> relativeUrls, CancellationToken ct)
    {
        var url = $"{GraphBaseUrl.TrimEnd('/')}/v1.0/$batch";
        var payload = new
        {
            requests = relativeUrls
                .Select((x, i) => new { id = i.ToString(System.Globalization.CultureInfo.InvariantCulture), method = "GET", url = x })
                .ToArray()
        };

        async Task<HttpRequestMessage> requestFactory(CancellationToken rct)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, new Uri(url));
            req.Headers.Authorization = await GetAuthenticationHeaderAsync(false, rct).ConfigureAwait(false);
            req.Headers.Accept.Clear();
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Content = JsonContent.Create(payload);
            return req;
        }

        using var resp = await SendWithRetryShortAsync(requestFactory, ct).ConfigureAwait(false);
        await EnsureOfficeApiSuccessAsync(resp, ct).ConfigureAwait(false);
        return (await ParseResponseJson<GraphBatchResult>(resp, ct).ConfigureAwait(false)).Responses;
    }
}
