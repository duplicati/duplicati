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


using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Duplicati.Library.Utility;

namespace Duplicati.Library.SecretProvider;

/// <summary>
/// Client for the parts of the HashiCorp Vault HTTP API that the secret provider uses:
/// the AppRole login and version 2 of the key/value secrets engine
/// </summary>
internal sealed class HCVaultClient
{
    /// <summary>
    /// The most characters of an error reply to put in the message of an exception
    /// </summary>
    private const int MaxErrorReplyLength = 500;

    /// <summary>
    /// The HTTP client, with the headers of all requests
    /// </summary>
    private readonly HttpClient _client;
    /// <summary>
    /// The path of the secrets engine
    /// </summary>
    private readonly string _mountPoint;
    /// <summary>
    /// True to send the token in the X-Vault-Token header, false for the Authorization header
    /// </summary>
    private readonly bool _useVaultTokenHeader;

    /// <summary>
    /// Creates a client
    /// </summary>
    /// <param name="server">The address of the server</param>
    /// <param name="mountPoint">The path of the secrets engine</param>
    /// <param name="vaultNamespace">The namespace, or null to use none</param>
    /// <param name="timeout">How long a request may take, or null for the default</param>
    /// <param name="useVaultTokenHeader">True to send the token in the X-Vault-Token header, false for the Authorization header</param>
    public HCVaultClient(System.Uri server, string mountPoint, string? vaultNamespace, TimeSpan? timeout, bool useVaultTokenHeader)
    {
        _mountPoint = EscapePath(mountPoint);
        _useVaultTokenHeader = useVaultTokenHeader;

        _client = HttpClientHelper.CreateClient(new HttpClientHandler());
        _client.BaseAddress = server;
        if (timeout is { } value)
            _client.Timeout = value;

        // A Vault agent can be set to refuse requests without this header
        _client.DefaultRequestHeaders.Add("X-Vault-Request", "true");
        if (!string.IsNullOrWhiteSpace(vaultNamespace))
            _client.DefaultRequestHeaders.Add("X-Vault-Namespace", vaultNamespace);
    }

    /// <summary>
    /// Uses a token for the requests
    /// </summary>
    /// <param name="token">The token</param>
    public void SetToken(string token)
    {
        if (_useVaultTokenHeader)
            _client.DefaultRequestHeaders.Add("X-Vault-Token", token);
        else
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>
    /// Gets a token with the AppRole method, and uses it for the requests
    /// </summary>
    /// <param name="roleId">The id of the role</param>
    /// <param name="secretId">The secret id of the role</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public async Task LoginAsync(string roleId, string secretId, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Post, "auth/approle/login", new { role_id = roleId, secret_id = secretId }, cancellationToken).ConfigureAwait(false);
        SetToken(GetObject(response, "auth") is { } auth && auth.TryGetProperty("client_token", out var token) && token.GetString() is { Length: > 0 } value
            ? value
            : throw new InvalidDataException("The Vault server did not return a token for the login"));
    }

    /// <summary>
    /// Reads the current version of a secret
    /// </summary>
    /// <param name="path">The path of the secret</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The values of the secret, or null if the reply has none</returns>
    public async Task<Dictionary<string, JsonElement>?> ReadSecretAsync(string path, CancellationToken cancellationToken)
    {
        var response = await SendAsync(HttpMethod.Get, $"{_mountPoint}/data/{EscapePath(path)}", null, cancellationToken).ConfigureAwait(false);
        return GetObject(GetObject(response, "data"), "data")?.Deserialize<Dictionary<string, JsonElement>>();
    }

    /// <summary>
    /// Checks that a secret exists, by reading its metadata
    /// </summary>
    /// <param name="path">The path of the secret</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public Task ReadSecretMetadataAsync(string path, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Get, $"{_mountPoint}/metadata/{EscapePath(path)}", null, cancellationToken);

    /// <summary>
    /// Writes a new version of a secret
    /// </summary>
    /// <param name="path">The path of the secret</param>
    /// <param name="values">The values of the secret</param>
    /// <param name="cancellationToken">The cancellation token</param>
    public Task WriteSecretAsync(string path, Dictionary<string, string> values, CancellationToken cancellationToken)
        => SendAsync(HttpMethod.Post, $"{_mountPoint}/data/{EscapePath(path)}", new { data = values }, cancellationToken);

    /// <summary>
    /// Sends a request
    /// </summary>
    /// <param name="method">The method</param>
    /// <param name="path">The path, without the version of the API</param>
    /// <param name="body">The object to send as JSON, or null to send nothing</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The reply, or null if it is empty</returns>
    /// <exception cref="HttpRequestException">The server returned an error; the status code is set, and the message has the reply</exception>
    private async Task<JsonElement?> SendAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, $"v1/{path}");
        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var content = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"The Vault server returned {(int)response.StatusCode} ({response.StatusCode}): {(content.Length > MaxErrorReplyLength ? content.Substring(0, MaxErrorReplyLength) + "..." : content)}", null, response.StatusCode);

        return string.IsNullOrWhiteSpace(content) ? null : JsonSerializer.Deserialize<JsonElement>(content);
    }

    /// <summary>
    /// Escapes a path for use in the address of a request, so a character such as # or ? stays part of the path
    /// </summary>
    /// <param name="path">The path, with / between the parts</param>
    /// <returns>The escaped path, without a leading or trailing /</returns>
    private static string EscapePath(string path)
        => string.Join("/", path.Trim('/').Split('/').Select(Uri.EscapeDataString));

    /// <summary>
    /// Gets an object inside another
    /// </summary>
    /// <param name="element">The object to look in, or null</param>
    /// <param name="name">The name of the property</param>
    /// <returns>The object, or null if there is none</returns>
    private static JsonElement? GetObject(JsonElement? element, string name)
        => element is { ValueKind: JsonValueKind.Object } parent && parent.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object
            ? value
            : null;
}
