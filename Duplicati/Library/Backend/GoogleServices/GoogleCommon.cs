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

using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Duplicati.StreamUtil;

namespace Duplicati.Library.Backend.GoogleServices
{
    internal static class GoogleCommon
    {
        /// <summary>
        /// The size of upload chunks
        /// </summary>
        private const long UPLOAD_CHUNK_SIZE = 1024 * 1024 * 10;

        /// <summary>
        /// How long to wait for the body of a failed response
        /// </summary>
        private static readonly TimeSpan ERROR_BODY_TIMEOUT = TimeSpan.FromSeconds(30);

        /// <summary>
        /// The reasons Google gives for a rate limit. Google reports them with 403 Forbidden,
        /// the same status it uses for a missing permission, and asks for the request to be
        /// repeated with exponential backoff:
        /// https://developers.google.com/workspace/drive/api/guides/handle-errors
        /// </summary>
        private static readonly HashSet<string> RATE_LIMIT_REASONS = new(StringComparer.OrdinalIgnoreCase)
        {
            "rateLimitExceeded",
            "userRateLimitExceeded"
        };

        /// <summary>
        /// Rethrows a failed request with the reason Google gives in the error body, so that
        /// the log tells a rate limit from a missing permission. A rate limit carries a
        /// <see cref="TooManyRequestException"/> as the inner exception. A response without
        /// a Google error body is left alone.
        /// </summary>
        /// <param name="ex">The exception for the failed request</param>
        /// <param name="response">The response, if one was received</param>
        /// <param name="cancellationToken">The cancellation token</param>
        public static async Task ThrowWithErrorReasonAsync(Exception ex, HttpResponseMessage? response, CancellationToken cancellationToken)
        {
            if (ex is not HttpRequestException || response == null)
                return;

            var (reasons, message) = await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
            if (reasons.Count == 0 && string.IsNullOrWhiteSpace(message))
                return;

            throw CreateException(HttpRequestError.Unknown, ex.Message, response, reasons, message, ex);
        }

        /// <summary>
        /// Creates the exception for a response with a status the caller did not expect, with the
        /// reason Google gives in the error body. A rate limit carries a
        /// <see cref="TooManyRequestException"/> as the inner exception; status 429 counts as one
        /// even without a body.
        /// </summary>
        /// <param name="response">The response</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The exception to throw</returns>
        private static async Task<HttpRequestException> CreateUnexpectedStatusExceptionAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            var (reasons, message) = await ReadErrorBodyAsync(response, cancellationToken).ConfigureAwait(false);
            return CreateException(HttpRequestError.HttpProtocolError, string.Format("Unexpected status code: {0}", (int)response.StatusCode), response, reasons, message, null);
        }

        /// <summary>
        /// Reads the reasons and the message from the error body of a failed response
        /// </summary>
        /// <param name="response">The response</param>
        /// <param name="cancellationToken">The cancellation token</param>
        /// <returns>The reasons found, and the message if any; nothing if the body cannot be read</returns>
        private static async Task<(IReadOnlyList<string> Reasons, string? Message)> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
        {
            string body;
            try
            {
                body = await Utility.Utility.WithTimeout(ERROR_BODY_TIMEOUT, cancellationToken, ct => response.Content.ReadAsStringAsync(ct)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Keep the original failure if the body cannot be read
                return ([], null);
            }

            return ParseErrorBody(body);
        }

        /// <summary>
        /// Creates the exception for a failed response, adding the reason Google gave if there is one
        /// </summary>
        /// <param name="error">The kind of failure</param>
        /// <param name="text">The message without the reason</param>
        /// <param name="response">The response</param>
        /// <param name="reasons">The reasons found in the error body</param>
        /// <param name="message">The message found in the error body, if any</param>
        /// <param name="inner">The exception to keep as the inner exception, unless it is a rate limit</param>
        /// <returns>The exception to throw</returns>
        private static HttpRequestException CreateException(HttpRequestError error, string text, HttpResponseMessage response, IReadOnlyList<string> reasons, string? message, Exception? inner)
        {
            if (reasons.Count > 0 || !string.IsNullOrWhiteSpace(message))
                text = $"{text} Google reason: {(reasons.Count == 0 ? "none" : string.Join(", ", reasons))}, message: {message}";

            var rateLimited = response.StatusCode == HttpStatusCode.TooManyRequests || reasons.Any(RATE_LIMIT_REASONS.Contains);

            return new HttpRequestException(error, text, rateLimited ? new TooManyRequestException(response.Headers.RetryAfter!) : inner, response.StatusCode);
        }

        /// <summary>
        /// Determines whether the failure is a rate limit marked by <see cref="ThrowWithErrorReasonAsync"/>
        /// </summary>
        /// <param name="ex">The exception to inspect</param>
        /// <returns><c>true</c> if the request was refused by a rate limit</returns>
        public static bool IsRateLimited(Exception ex)
            => ex.InnerException is TooManyRequestException;

        /// <summary>
        /// Extracts the reasons and the message from a Google error body of the form
        /// <c>{"error":{"errors":[{"reason":...}],"message":...}}</c>
        /// </summary>
        /// <param name="body">The response body</param>
        /// <returns>The reasons found, and the message if any</returns>
        internal static (IReadOnlyList<string> Reasons, string? Message) ParseErrorBody(string? body)
        {
            if (string.IsNullOrWhiteSpace(body))
                return ([], null);

            try
            {
                if (JsonNode.Parse(body) is not JsonObject root || root["error"] is not JsonObject error)
                    return ([], null);

                var reasons = (error["errors"] as JsonArray ?? [])
                    .OfType<JsonObject>()
                    .Select(x => GetString(x["reason"]))
                    .Where(x => !string.IsNullOrWhiteSpace(x))
                    .Select(x => x!)
                    .ToList();

                var message = GetString(error["message"]);
                return (reasons, message);

                static string? GetString(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
            }
            catch (JsonException)
            {
                return ([], null);
            }
        }

        /// <summary>
        /// Helper method that queries a resumeable upload uri for progress
        /// </summary>
        /// <typeparam name="T">The type of data in the response.</typeparam>
        /// <param name="oauth">The Oauth instance</param>
        /// <param name="uploaduri">The resumeable uploaduri</param>
        /// <param name="streamlength">The length of the entire stream</param>
        /// <param name="shortTimeout">The short request timeout.</param>
        /// <param name="readWriteTimeout">The read write timeout.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Tuple with the range and the response.</returns>
        private static async Task<(long, T? Response)> QueryUploadRange<T>(JsonWebHelperHttpClient oauth, string uploaduri, long streamlength, TimeSpan shortTimeout, TimeSpan readWriteTimeout, CancellationToken cancellationToken)
            where T : class
        {
            using var req = await oauth.CreateRequestAsync(uploaduri, HttpMethod.Put, cancellationToken);
            req.Content = new ByteArrayContent(Array.Empty<byte>());
            req.Content.Headers.Add("Content-Range", $"bytes */{streamlength}");

            using var resp = await Library.Utility.Utility.WithTimeout(
                shortTimeout,
                cancellationToken,
                ct => oauth.GetResponseUncheckedAsync(req, HttpCompletionOption.ResponseContentRead, ct)
            ).ConfigureAwait(false);

            var code = (int)resp.StatusCode;

            // If the upload is completed, we get 201 or 200
            if (code >= 200 && code <= 299)
            {
                // No timeout here, beause the response content is already read
                var response = await resp.Content.ReadFromJsonAsync<T>(cancellationToken);
                if (response == null)
                    throw new Exception(string.Format("Upload succeeded, but no data was returned, status code: {0}", code));

                return (streamlength, response);
            }

            if (code == 308)
            {
                // A lack of a Range header is undocumented, 
                // but seems to occur when no data has reached the server:
                // https://code.google.com/a/google.com/p/apps-api-issues/issues/detail?id=3884

                if (!resp.Headers.TryGetValues("Range", out var rangeValues))
                    return (0, null);

                return (long.Parse(rangeValues.First().Split('-')[1]) + 1, null);
            }
            else
                throw await CreateUnexpectedStatusExceptionAsync(resp, cancellationToken).ConfigureAwait(false);

        }

        /// <summary>
        /// Uploads the requestdata as JSON and starts a resumeable upload session, then uploads the stream in chunks
        /// </summary>
        /// <returns>Serialized result of the last request.</returns>
        /// <param name="oauth">The Oauth instance.</param>
        /// <param name="requestdata">The data to submit as JSON metadata.</param>
        /// <param name="url">The URL to register the upload session against.</param>
        /// <param name="endpoint">The address the upload session is kept on, or <c>null</c> to use the address of the session as the service gives it.</param>
        /// <param name="stream">The stream with content data to upload.</param>
        /// <param name="shortTimeout">The short request timeout.</param>
        /// <param name="readWriteTimeout">The read write timeout.</param>
        /// <param name="uploadCompletionTimeout">The time an upload has to complete after the last byte has been read.</param>
        /// <param name="method">The HTTP Method.</param>
        /// <typeparam name="TRequest">The type of data to upload as metadata.</typeparam>
        /// <typeparam name="TResponse">The type of data returned from the upload.</typeparam>
        public static async Task<TResponse> ChunkedUploadWithResumeAsync<TRequest, TResponse>(JsonWebHelperHttpClient oauth, TRequest requestdata, string url, string? endpoint, Stream stream, TimeSpan shortTimeout, TimeSpan readWriteTimeout, TimeSpan uploadCompletionTimeout, CancellationToken cancelToken, HttpMethod method)
            where TRequest : class
            where TResponse : class
        {
            using var req = await oauth.CreateRequestAsync(url, method, cancelToken);
            if (requestdata != null)
                req.Content = JsonContent.Create(requestdata);
            req.Headers.Add("X-Upload-Content-Type", "application/octet-stream");
            req.Headers.Add("X-Upload-Content-Length", stream.Length.ToString());

            var uploaduri = await Utility.Utility.WithTimeout(shortTimeout, cancelToken, async ct =>
            {
                using var resp = await oauth.GetResponseAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                if (!resp.Headers.TryGetValues("Location", out var locationValues) || string.IsNullOrWhiteSpace(locationValues.FirstOrDefault()))
                    throw new HttpRequestException(HttpRequestError.Unknown, "Failed to start upload session", null, resp.StatusCode);

                return locationValues.First();
            }).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(uploaduri))
                throw new Exception("Failed to start upload session");

            return await ChunkedUploadAsync<TResponse>(oauth, KeepOnEndpoint(uploaduri, endpoint), stream, shortTimeout, readWriteTimeout, uploadCompletionTimeout, cancelToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Moves the address of an upload session to the endpoint the requests are sent to.
        /// The service answers with the address it knows itself by: Google behind a proxy names Google, and an emulator
        /// behind a mapped port names the port inside its container. The data and the credentials would go to that address,
        /// which can be one that cannot be reached, and is not the one the user chose to send them to.
        /// </summary>
        /// <param name="sessionUrl">The address of the upload session, as the service gave it</param>
        /// <param name="endpoint">The address the requests are sent to, without a trailing slash, or <c>null</c> to use the address as it is</param>
        /// <returns>The address of the upload session at the endpoint</returns>
        internal static string KeepOnEndpoint(string sessionUrl, string? endpoint)
        {
            if (endpoint == null)
                return sessionUrl;

            string pathAndQuery;
            // On Linux and macOS a path is read as an absolute file address, so it is checked for first
            if (sessionUrl.StartsWith('/') && !sessionUrl.StartsWith("//", StringComparison.Ordinal))
                pathAndQuery = sessionUrl;
            else if (Uri.TryCreate(sessionUrl, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
                pathAndQuery = uri.PathAndQuery;
            else
                throw new HttpRequestException(HttpRequestError.InvalidResponse, "The service answered with an upload session address that cannot be used");

            // A service that knows it is reached below a path has that path in the address already
            var target = new Uri(endpoint);
            var prefix = target.AbsolutePath.TrimEnd('/');
            if (prefix.Length > 0 && !pathAndQuery.StartsWith(prefix + "/", StringComparison.Ordinal))
                pathAndQuery = prefix + pathAndQuery;

            return target.GetLeftPart(UriPartial.Authority) + pathAndQuery;
        }

        /// <summary>
        /// Helper method that performs a chunked upload, and queries for http status after each chunk
        /// </summary>
        /// <returns>The response item</returns>
        /// <param name="oauth">The Oauth instance</param>
        /// <param name="uploaduri">The resumeable uploaduri</param>
        /// <param name="stream">The stream with data to upload.</param>
        /// <param name="shortTimeout">The short request timeout.</param>
        /// <param name="readWriteTimeout">The read write timeout.</param>
        /// <param name="uploadCompletionTimeout">The time an upload has to complete after the last byte has been read.</param>
        /// <typeparam name="T">The type of data in the response.</typeparam>
        private static async Task<T> ChunkedUploadAsync<T>(JsonWebHelperHttpClient oauth, string uploaduri, Stream stream, TimeSpan shortTimeout, TimeSpan readWriteTimeout, TimeSpan uploadCompletionTimeout, CancellationToken cancelToken)
            where T : class
        {
            var queryRange = false;
            var retries = 0;
            var offset = 0L;

            // The server may take only a part of a chunk, and a failed chunk is resumed from the bytes the server has,
            // so the upload can go back within the last chunk. A stream that cannot seek is read into a buffer,
            // which holds the bytes from the offset to the position of the stream.
            var buffer = stream.CanSeek ? null : new byte[UPLOAD_CHUNK_SIZE];
            var bufferStart = 0L;
            var bufferLength = 0;

            // Repeatedly try uploading until all retries are done
            while (true)
            {
                try
                {
                    if (queryRange)
                    {
                        (offset, var re) = await QueryUploadRange<T>(oauth, uploaduri, stream.Length, shortTimeout, readWriteTimeout, cancelToken).ConfigureAwait(false);
                        queryRange = false;

                        if (re != null)
                            return re;
                    }

                    var chunkSize = Math.Min(UPLOAD_CHUNK_SIZE, stream.Length - offset);
                    Stream ls;
                    if (buffer == null)
                    {
                        //Seek into the right place
                        if (stream.Position != offset)
                            stream.Position = offset;

                        ls = new ReadLimitLengthStream(stream, offset, chunkSize);
                    }
                    else
                    {
                        // The bytes before the offset are on the server, and the bytes after the buffer are still in the stream
                        if (offset < bufferStart || offset > bufferStart + bufferLength)
                            throw new InvalidOperationException(string.Format("Cannot resume the upload at byte {0}, as the stream cannot seek and only bytes {1} to {2} are kept", offset, bufferStart, bufferStart + bufferLength));

                        var kept = (int)(bufferStart + bufferLength - offset);
                        Buffer.BlockCopy(buffer, bufferLength - kept, buffer, 0, kept);
                        bufferStart = offset;
                        bufferLength = kept;

                        while (bufferLength < chunkSize)
                        {
                            var read = await stream.ReadAsync(buffer.AsMemory(bufferLength, (int)chunkSize - bufferLength), cancelToken).ConfigureAwait(false);
                            if (read == 0)
                                throw new InvalidDataException(string.Format("The stream ended at byte {0}, before its length of {1}", bufferStart + bufferLength, stream.Length));
                            bufferLength += read;
                        }

                        ls = new MemoryStream(buffer, 0, (int)chunkSize, false);
                    }

                    using var req = await oauth.CreateRequestAsync(uploaduri, HttpMethod.Put, cancelToken);
                    using var _ls = ls;
                    // The chunk stream is used as the request body and is only read
                    // by the HTTP stack, so the read timeout must be observed here.
                    HttpResponseMessage? chunkResponse = null;
                    await Utility.Utility.WithUploadTimeout(ls, readWriteTimeout, uploadCompletionTimeout, cancelToken, async (ts, ct) =>
                    {
                        req.Content = new StreamContent(ts);
                        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                        // An empty chunk has no valid byte range ("bytes 0--1/0" is malformed),
                        // which happens when uploading a zero-byte file. The unsatisfied range
                        // form is what the protocol expects for an empty stream.
                        req.Content.Headers.Add("Content-Range", chunkSize == 0
                            ? $"bytes */{stream.Length}"
                            : $"bytes {offset}-{offset + chunkSize - 1}/{stream.Length}");
                        chunkResponse = await oauth.GetResponseUncheckedAsync(req, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
                    }).ConfigureAwait(false);
                    using var resp = chunkResponse!;

                    // Check the response
                    var code = (int)resp.StatusCode;

                    if ((int)resp.StatusCode == 308 &&
                        resp.Headers.TryGetValues("Range", out var rangeValues) &&
                        !string.IsNullOrWhiteSpace(rangeValues.FirstOrDefault()))
                    {
                        offset = long.Parse(rangeValues.First().Split('-')[1]) + 1;
                        retries = 0;
                    }
                    else if (code >= 200 && code <= 299)
                    {
                        offset += chunkSize;
                        if (offset != stream.Length)
                            throw new HttpRequestException(HttpRequestError.HttpProtocolError, string.Format("Upload succeeded prematurely. Uploaded: {0}, total size: {1}", offset, stream.Length), null, resp.StatusCode);

                        //Verify that the response is also valid (no timeout guard, as we already read the content)
                        return await resp.Content.ReadFromJsonAsync<T>(cancelToken).ConfigureAwait(false)
                            ?? throw new HttpRequestException(HttpRequestError.HttpProtocolError, string.Format("Upload succeeded, but no data was returned, status code: {0}", code), null, resp.StatusCode);
                    }
                    else
                    {
                        throw await CreateUnexpectedStatusExceptionAsync(resp, cancelToken).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    var retry = false;

                    // Check for HttpRequestException and inspect status code if available
                    if (ex is HttpRequestException httpEx && httpEx.StatusCode.HasValue)
                    {
                        var code = (int)httpEx.StatusCode.Value;
                        retry = (code >= 500 && code <= 599) || IsRateLimited(httpEx);
                    }
                    else if (ex is IOException ||
                             ex is System.Net.Sockets.SocketException ||
                             ex.InnerException is IOException ||
                             ex.InnerException is System.Net.Sockets.SocketException)
                    {
                        retry = true;
                    }

                    // Retry with exponential backoff
                    if (retry && retries < 5)
                    {
                        Thread.Sleep(TimeSpan.FromSeconds(Math.Pow(2, retries)));
                        retries++;

                        // Ask server where we left off
                        queryRange = true;
                    }
                    else
                    {
                        throw;
                    }
                }
            }
        }
    }
}

