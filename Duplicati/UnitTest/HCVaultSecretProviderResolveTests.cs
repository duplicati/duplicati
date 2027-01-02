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

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Resolves secrets from a local listener that answers like the KV v2 engine of a HashiCorp Vault server
/// </summary>
[TestFixture]
public class HCVaultSecretProviderResolveTests
{
    private const string Mount = "kv";

    /// <summary>
    /// A request received by the fake server
    /// </summary>
    /// <param name="Method">The HTTP method</param>
    /// <param name="Path">The path, as sent</param>
    /// <param name="Token">The Authorization header, or the X-Vault-Token header if there is none</param>
    /// <param name="Namespace">The X-Vault-Namespace header</param>
    /// <param name="Body">The body; empty if there is none</param>
    private sealed record VaultRequest(string Method, string Path, string? Token, string? Namespace, string Body);

    /// <summary>
    /// Serves the given KV v2 secrets (path to key/value pairs) until disposed
    /// </summary>
    private sealed class FakeVault : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, Dictionary<string, string?>> _secrets;
        private readonly Task _loop;

        /// <summary>
        /// The requests, in the order received
        /// </summary>
        public ConcurrentQueue<VaultRequest> Requests { get; } = new();

        public int Port { get; }

        public FakeVault(Dictionary<string, Dictionary<string, string?>> secrets)
        {
            _secrets = secrets;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener.Prefixes.Add($"http://localhost:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync().ConfigureAwait(false);
                }
                catch (Exception) when (!_listener.IsListening)
                {
                    return;
                }

                var prefix = $"/v1/{Mount}/data/";
                var rawPath = context.Request.RawUrl!.Split('?')[0];
                var path = Uri.UnescapeDataString(rawPath);
                var headers = context.Request.Headers;
                using var reader = new StreamReader(context.Request.InputStream);
                var requestBody = await reader.ReadToEndAsync().ConfigureAwait(false);
                Requests.Enqueue(new VaultRequest(context.Request.HttpMethod, rawPath, headers["Authorization"] ?? headers["X-Vault-Token"], headers["X-Vault-Namespace"], requestBody));

                if (context.Request.HttpMethod == "POST")
                {
                    var reply = path == "/v1/auth/approle/login" ? "{\"auth\":{\"client_token\":\"role-token\"}}" : "{\"data\":{\"version\":1}}";
                    await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(reply)).ConfigureAwait(false);
                    context.Response.Close();
                    continue;
                }

                if (path.StartsWith($"/v1/{Mount}/metadata/", StringComparison.Ordinal) && _secrets.ContainsKey(path.Substring($"/v1/{Mount}/metadata/".Length)))
                {
                    await context.Response.OutputStream.WriteAsync("{\"data\":{}}"u8.ToArray()).ConfigureAwait(false);
                    context.Response.Close();
                    continue;
                }

                if (context.Request.HttpMethod == "GET" && path.StartsWith(prefix, StringComparison.Ordinal)
                    && _secrets.TryGetValue(path.Substring(prefix.Length), out var data))
                {
                    var body = JsonSerializer.Serialize(new
                    {
                        request_id = Guid.NewGuid().ToString(),
                        lease_id = "",
                        renewable = false,
                        lease_duration = 0,
                        data = new
                        {
                            data,
                            metadata = new { created_time = "2026-10-04T00:00:00Z", deletion_time = "", destroyed = false, version = 1 }
                        }
                    });
                    var bytes = Encoding.UTF8.GetBytes(body);
                    context.Response.ContentType = "application/json";
                    context.Response.StatusCode = 200;
                    await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                }
                else
                {
                    var bytes = Encoding.UTF8.GetBytes("{\"errors\":[\"" + new string('x', 2000) + "\"]}");
                    context.Response.ContentType = "application/json";
                    context.Response.StatusCode = 404;
                    await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                }
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _listener.Stop();
            _listener.Close();
            try { _loop.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static async Task<HCVaultSecretProvider> CreateAsync(FakeVault vault, string query)
    {
        var provider = new HCVaultSecretProvider();
        await provider.InitializeAsync(new Uri($"hcv://localhost:{vault.Port}/?connection-type=http&mount={Mount}&{query}"), CancellationToken.None).ConfigureAwait(false);
        return provider;
    }

    private static async Task<Dictionary<string, string>> ResolveAsync(FakeVault vault, string secrets, string key)
    {
        var provider = await CreateAsync(vault, $"token=test-token&secrets={secrets}").ConfigureAwait(false);
        return await provider.ResolveSecretsAsync(new[] { key }, CancellationToken.None).ConfigureAwait(false);
    }

    [Test]
    public async Task ResolvesAKeyFromTheListedSecret_Async()
    {
        using var vault = new FakeVault(new()
        {
            ["duplicati"] = new() { ["ENCRYPTION_KEY"] = "value-from-secret", ["OTHER"] = "other" }
        });

        var result = await ResolveAsync(vault, "duplicati", "ENCRYPTION_KEY");

        Assert.That(result["ENCRYPTION_KEY"], Is.EqualTo("value-from-secret"));
    }

    [Test]
    public async Task ResolvesAKeyStoredUnderItsOwnPath_Async()
    {
        using var vault = new FakeVault(new()
        {
            ["probe"] = new() { ["dummy"] = "value" },
            ["ENCRYPTION_KEY"] = new() { ["ENCRYPTION_KEY"] = "value-from-path" }
        });

        var result = await ResolveAsync(vault, "probe", "ENCRYPTION_KEY");

        Assert.That(result["ENCRYPTION_KEY"], Is.EqualTo("value-from-path"));
    }

    [Test]
    public async Task ResolvesTheOnlyValueStoredUnderTheKeyPath_Async()
    {
        using var vault = new FakeVault(new()
        {
            ["probe"] = new() { ["dummy"] = "value" },
            ["ENCRYPTION_KEY"] = new() { ["value"] = "only-value" }
        });

        var result = await ResolveAsync(vault, "probe", "ENCRYPTION_KEY");

        Assert.That(result["ENCRYPTION_KEY"], Is.EqualTo("only-value"));
    }

    private static FakeVault CreateVault()
        => new(new() { ["probe"] = new() { ["dummy"] = "value" } });

    [Test]
    public async Task LogsInWithTheClientIdAndSecret_Async()
    {
        using var vault = CreateVault();
        await CreateAsync(vault, "client-id=id&client-secret=pass&secrets=probe");

        Assert.That(vault.Requests, Is.EqualTo(new[]
        {
            new VaultRequest("POST", "/v1/auth/approle/login", null, null, "{\"role_id\":\"id\",\"secret_id\":\"pass\"}"),
            new VaultRequest("GET", $"/v1/{Mount}/data/probe", "Bearer role-token", null, "")
        }));
    }

    [TestCase("", "Bearer test-token", null)]
    [TestCase("&Namespace=team", "Bearer test-token", "team")]
    [TestCase("&UseVaultTokenHeaderInsteadOfAuthorizationHeader=true", "test-token", null)]
    public async Task SendsTheTokenAndTheNamespace_Async(string query, string expectedToken, string expectedNamespace)
    {
        using var vault = CreateVault();
        await CreateAsync(vault, "token=test-token&secrets=probe" + query);

        Assert.That(vault.Requests, Is.EqualTo(new[] { new VaultRequest("GET", $"/v1/{Mount}/data/probe", expectedToken, expectedNamespace, "") }));
    }

    [Test]
    public async Task WritesASecret_Async()
    {
        using var vault = CreateVault();
        var provider = await CreateAsync(vault, "token=test-token&secrets=probe");
        await provider.SetSecretAsync("new", "value", overwrite: false, CancellationToken.None);

        Assert.That(vault.Requests.Skip(1), Is.EqualTo(new[]
        {
            new VaultRequest("GET", $"/v1/{Mount}/metadata/new", "Bearer test-token", null, ""),
            new VaultRequest("POST", $"/v1/{Mount}/data/new", "Bearer test-token", null, "{\"data\":{\"new\":\"value\"}}")
        }));
    }

    [Test]
    public async Task DoesNotOverwriteASecretUnlessAsked_Async()
    {
        using var vault = CreateVault();
        var provider = await CreateAsync(vault, "token=test-token&secrets=probe");

        Assert.That(async () => await provider.SetSecretAsync("probe", "value", overwrite: false, CancellationToken.None), Throws.InstanceOf<UserInformationException>());
        Assert.That(vault.Requests.Select(x => x.Method), Has.None.EqualTo("POST"));

        await provider.SetSecretAsync("probe", "value", overwrite: true, CancellationToken.None);
        Assert.That(vault.Requests.Select(x => x.Method), Has.Some.EqualTo("POST"));
    }

    [Test]
    public void AnErrorFromTheServerIsShown()
    {
        using var vault = CreateVault();

        Assert.That(async () => await CreateAsync(vault, "token=test-token&secrets=missing"),
            Throws.InstanceOf<HttpRequestException>().With.Message.Contains("404").And.Message.Contains("errors").And.Message.Length.LessThan(600));
    }

    [Test]
    public async Task EscapesThePathOfASecret_Async()
    {
        using var vault = new FakeVault(new() { ["folder/a b#c?d"] = new() { ["KEY"] = "value" } });
        var result = await ResolveAsync(vault, "folder/a b%23c%3Fd", "KEY");

        Assert.That(result["KEY"], Is.EqualTo("value"));
        Assert.That(vault.Requests.First().Path, Is.EqualTo($"/v1/{Mount}/data/folder/a%20b%23c%3Fd"));
    }

    [Test]
    public void AnEmptyMountPointIsRefused()
    {
        using var vault = CreateVault();
        var provider = new HCVaultSecretProvider();

        Assert.That(async () => await provider.InitializeAsync(new Uri($"hcv://localhost:{vault.Port}/?connection-type=http&mount=&token=test-token&secrets=probe"), CancellationToken.None),
            Throws.InstanceOf<UserInformationException>());
        Assert.That(vault.Requests, Is.Empty);
    }
}
