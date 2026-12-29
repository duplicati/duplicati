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
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the AWS secret provider against a local server
/// </summary>
[TestFixture]
[Category("SecretProviders")]
public class AWSSecretProviderTests
{
    /// <summary>
    /// Answers the calls to the AWS Secrets Manager that the provider makes
    /// </summary>
    private sealed class FakeSecretsManager : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public string Url { get; }
        public ConcurrentDictionary<string, string> Secrets { get; } = new();

        public FakeSecretsManager()
        {
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                Url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
            }

            _listener.Prefixes.Add(Url);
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
                catch (Exception ex) when (ex is HttpListenerException || !_listener.IsListening)
                {
                    return;
                }

                var request = (await JsonNode.ParseAsync(context.Request.InputStream).ConfigureAwait(false))!;
                var id = (string?)request["SecretId"] ?? (string?)request["Name"];
                JsonNode answer;
                switch (context.Request.Headers["X-Amz-Target"]?.Split('.')[^1])
                {
                    case "ListSecrets":
                        answer = new JsonObject { ["SecretList"] = new JsonArray() };
                        break;
                    case "GetSecretValue" when Secrets.TryGetValue(id!, out var value):
                        answer = new JsonObject { ["Name"] = id, ["SecretString"] = value };
                        break;
                    case "PutSecretValue":
                    case "CreateSecret":
                        Secrets[id!] = (string)request["SecretString"]!;
                        answer = new JsonObject { ["Name"] = id };
                        break;
                    default:
                        context.Response.StatusCode = 400;
                        answer = new JsonObject { ["__type"] = "ResourceNotFoundException", ["message"] = "Secrets Manager can't find the specified secret." };
                        break;
                }

                context.Response.ContentType = "application/x-amz-json-1.1";
                await context.Response.OutputStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(answer)).ConfigureAwait(false);
                context.Response.Close();
            }
        }

        public async Task<AWSSecretProvider> ConnectAsync(string secrets, string extra = "")
        {
            var provider = new AWSSecretProvider();
            await provider.InitializeAsync(new Uri($"awssm://?access-id=id&secret-key=key&service-url={Uri.EscapeDataString(Url)}&secrets={Uri.EscapeDataString(secrets)}{extra}"), CancellationToken.None).ConfigureAwait(false);
            return provider;
        }

        public void Dispose()
        {
            _listener.Stop();
            _loop.Wait(TimeSpan.FromSeconds(5));
            _listener.Close();
        }
    }

    /// <summary>
    /// The secrets that AWS creates for its databases have the port as a number
    /// </summary>
    private const string DatabaseSecret = """{"username":"admin","password":"p1","port":5432,"tls":true,"none":null,"tags":["a"]}""";

    [Test]
    public async Task AwsSecretWithOtherThanTextIsRead()
    {
        using var server = new FakeSecretsManager();
        server.Secrets["db"] = DatabaseSecret;
        var provider = await server.ConnectAsync("db");

        var values = await provider.ResolveSecretsAsync(["password", "PORT", "tls"], CancellationToken.None);
        Assert.That(values["password"], Is.EqualTo("p1"));
        Assert.That(values["port"], Is.EqualTo("5432"));
        Assert.That(values["tls"], Is.EqualTo("true"));
        Assert.That(async () => await provider.ResolveSecretsAsync(["none"], CancellationToken.None), Throws.TypeOf<KeyNotFoundException>());
    }

    [Test]
    public async Task AwsSetSecretKeepsTheOtherValues()
    {
        using var server = new FakeSecretsManager();
        server.Secrets["db"] = DatabaseSecret;
        var provider = await server.ConnectAsync("db");

        Assert.That(async () => await provider.SetSecretAsync("Password", "p2", false, CancellationToken.None), Throws.TypeOf<UserInformationException>());
        await provider.SetSecretAsync("Password", "p2", true, CancellationToken.None);
        await provider.SetSecretAsync("new", "n", false, CancellationToken.None);

        Assert.That(JsonNode.DeepEquals(
            JsonNode.Parse(server.Secrets["db"]),
            JsonNode.Parse("""{"username":"admin","password":"p2","port":5432,"tls":true,"none":null,"tags":["a"],"new":"n"}""")), Is.True, server.Secrets["db"]);
    }

    [TestCase("a plain password")]
    [TestCase("[\"a\"]")]
    [TestCase("5")]
    public async Task AwsSetSecretDoesNotReplaceASecretWithoutKeys(string content)
    {
        using var server = new FakeSecretsManager();
        server.Secrets["plain"] = content;
        var provider = await server.ConnectAsync("plain");

        Assert.That(async () => await provider.SetSecretAsync("key", "value", true, CancellationToken.None), Throws.TypeOf<UserInformationException>());
        Assert.That(server.Secrets["plain"], Is.EqualTo(content));
    }

    /// <summary>
    /// A secret without keys does not keep the others from being used, nor from being read by its own name
    /// </summary>
    [Test]
    public async Task AwsSecretsWithoutKeysAreSkipped()
    {
        using var server = new FakeSecretsManager();
        server.Secrets["plain"] = "a plain password";
        server.Secrets["db"] = DatabaseSecret;
        var provider = await server.ConnectAsync("plain, db");

        var values = await provider.ResolveSecretsAsync(["password", "plain"], CancellationToken.None);
        Assert.That(values["password"], Is.EqualTo("p1"));
        Assert.That(values["plain"], Is.EqualTo("a plain password"));
    }

    [Test]
    public async Task AwsSetSecretCreatesTheSecret()
    {
        using var server = new FakeSecretsManager();
        var provider = await server.ConnectAsync("new");
        await provider.SetSecretAsync("key", "value", false, CancellationToken.None);
        Assert.That(server.Secrets["new"], Is.EqualTo("""{"key":"value"}"""));
    }
}
