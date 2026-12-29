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

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// A request to the simulated Google APIs
/// </summary>
/// <param name="Method">The HTTP method</param>
/// <param name="Path">The unescaped path</param>
/// <param name="Query">The query parameters</param>
/// <param name="Body">The uncompressed body, empty if there is none</param>
internal sealed record GoogleRestoreRequest(string Method, string Path, IReadOnlyDictionary<string, string?> Query, byte[] Body)
{
    /// <summary>
    /// The body as JSON
    /// </summary>
    public JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
}

/// <summary>
/// Answers the Google API requests made while restoring to a user of a simulated tenant
/// </summary>
internal abstract class GoogleRestoreFake : HttpMessageHandler
{
    /// <summary>
    /// The user the items are restored to
    /// </summary>
    public const string USER = "bob@example.com";

    /// <summary>
    /// The requests the fake has no answer for
    /// </summary>
    public readonly List<string> UnexpectedRequests = [];

    /// <summary>
    /// Answers a request
    /// </summary>
    /// <param name="request">The request</param>
    /// <returns>The response, or <c>null</c> if the request is not simulated</returns>
    protected abstract HttpResponseMessage? Answer(GoogleRestoreRequest request);

    /// <inheritdoc />
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        if (request.Content?.Headers.ContentEncoding.Contains("gzip") == true)
        {
            using var uncompressed = new MemoryStream();
            using (var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress))
                gzip.CopyTo(uncompressed);
            body = uncompressed.ToArray();
        }

        var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
        var parsed = new GoogleRestoreRequest(request.Method.Method, Uri.UnescapeDataString(request.RequestUri.AbsolutePath),
            query.AllKeys.OfType<string>().ToDictionary(x => x, x => query[x]), body);

        HttpResponseMessage response;
        lock (UnexpectedRequests)
        {
            if (parsed.Path == "/admin/directory/v1/users")
                response = Json(new { users = new[] { new { id = "user-1", primaryEmail = USER } } });
            else if (Answer(parsed) is { } answer)
                response = answer;
            else
            {
                UnexpectedRequests.Add($"{parsed.Method} {request.RequestUri.PathAndQuery}");
                response = GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.NotFound, "notFound", "Not simulated");
            }
        }

        response.RequestMessage = request;
        return response;
    }

    /// <summary>
    /// Builds a JSON response
    /// </summary>
    /// <param name="value">The value to send</param>
    /// <returns>The response</returns>
    protected static HttpResponseMessage Json(object value)
        => GoogleWorkspaceTestSupport.Json(HttpStatusCode.OK, JsonSerializer.Serialize(value));
}

/// <summary>
/// Hands restored items to the Google Workspace restore provider the way a restore does
/// </summary>
internal static class GoogleRestoreTestSupport
{
    /// <summary>
    /// An item to restore
    /// </summary>
    /// <param name="Path">The path below the restore target, separated with <c>/</c> and ending with it for a folder</param>
    /// <param name="Type">The source item type</param>
    /// <param name="Content">The content, or <c>null</c> for a folder</param>
    /// <param name="Metadata">The metadata besides the type</param>
    public sealed record Item(string Path, string Type, byte[]? Content, IReadOnlyDictionary<string, string?> Metadata);

    /// <summary>
    /// Restores items to the user of a simulated tenant
    /// </summary>
    /// <param name="fake">The simulated tenant</param>
    /// <param name="ignoreExisting">Whether the option to ignore existing items is set</param>
    /// <param name="items">The items to restore</param>
    /// <returns>The messages written during the restore, from information and up</returns>
    public static async Task<List<LogEntry>> RestoreAsync(GoogleRestoreFake fake, bool ignoreExisting, IEnumerable<Item> items)
    {
        var options = new Dictionary<string, string?>
        {
            ["google-client-id"] = "client",
            ["google-client-secret"] = "secret",
            ["google-refresh-token"] = "refresh",
            [OptionsHelper.GOOGLE_IGNORE_EXISTING_OPTION] = ignoreExisting.ToString(),
            ["overwrite"] = "true",
            ["machine-id"] = "test-machine",
        };

        var messages = new List<LogEntry>();
        var target = string.Join(Path.DirectorySeparatorChar, "Users", GoogleRestoreFake.USER, "");
        using (Log.StartIsolatingScope(true))
        using (Log.StartScope(messages.Add, x => x.Level >= LogMessageType.Information))
        using (GoogleWorkspaceTestSupport.UseHandler(fake))
        using (var provider = new RestoreProvider($"googleworkspace://{Uri.EscapeDataString(target)}", options))
        {
            // The provider builds the helper for its writes itself, so it has to be replaced
            typeof(RestoreProvider).GetField("_apiHelper", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(provider, GoogleWorkspaceTestSupport.CreateApiHelper(fake, OptionsHelper.ParseOptions(options), true));

            await provider.Initialize(CancellationToken.None);
            foreach (var item in items)
            {
                var path = target + item.Path.Replace('/', Path.DirectorySeparatorChar);
                if (item.Content != null)
                    using (var stream = await provider.OpenWrite(path, CancellationToken.None))
                        await stream.WriteAsync(item.Content);

                var metadata = new Dictionary<string, string?>(item.Metadata) { ["gsuite:Type"] = item.Type };
                await provider.WriteMetadata(path, metadata, false, false, false, CancellationToken.None);
            }

            await provider.Finalize(null, true, CancellationToken.None);
        }

        return messages;
    }
}
