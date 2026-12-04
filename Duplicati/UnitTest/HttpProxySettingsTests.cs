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
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The proxy options of the server set the proxy of every HTTP connection (#290)
/// </summary>
[NonParallelizable]
public class HttpProxySettingsTests
{
    private IWebProxy? _previousProxy;

    [SetUp]
    public void SaveDefaultProxy() => _previousProxy = HttpClient.DefaultProxy;

    [TearDown]
    public void RestoreDefaultProxy()
    {
        HttpClient.DefaultProxy = _previousProxy!;
        HttpProxySettings.ResetApplied();
    }

    private static Dictionary<string, string?> Options(params (string Key, string? Value)[] values)
        => values.ToDictionary(x => x.Key, x => x.Value);

    [Test]
    public void WithoutOptionsTheProxyOfTheSystemIsKept()
    {
        Assert.That(HttpProxySettings.CreateProxy(Options()), Is.Null);
        Assert.That(HttpProxySettings.Apply(Options()), Is.False);
        Assert.That(HttpClient.DefaultProxy, Is.SameAs(_previousProxy));
    }

    [Test]
    public void NoneConnectsDirectly()
    {
        var proxy = HttpProxySettings.CreateProxy(Options((HttpProxySettings.HTTP_PROXY_OPTION, "none")));
        Assert.That(proxy, Is.Not.Null);
        Assert.That(proxy!.IsBypassed(new Uri("https://example.com/")), Is.True);
    }

    [TestCase("http://proxy.example.com:3128")]
    [TestCase("https://proxy.example.com")]
    [TestCase("socks5://127.0.0.1:1080")]
    [TestCase("socks4a://127.0.0.1:1080/")]
    public void AProxyAddressIsUsed(string address)
    {
        var proxy = HttpProxySettings.CreateProxy(Options((HttpProxySettings.HTTP_PROXY_OPTION, address)));
        var destination = new Uri("https://example.com/");
        Assert.That(proxy!.IsBypassed(destination), Is.False);
        Assert.That(proxy.GetProxy(destination), Is.EqualTo(new Uri(address)));
    }

    [TestCase("proxy.example.com:3128")]
    [TestCase("ftp://proxy.example.com")]
    [TestCase("http://user:secret@proxy.example.com:3128")]
    [TestCase("http://proxy.example.com/path")]
    [TestCase("not a url")]
    public void AnAddressThatIsNotAProxyIsRejected(string address)
    {
        Assert.Throws<UserInformationException>(() => HttpProxySettings.CreateProxy(Options((HttpProxySettings.HTTP_PROXY_OPTION, address))));
    }

    [Test]
    public void TheBypassListMatchesHostsWithWildcards()
    {
        var proxy = HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_BYPASS_OPTION, "*.internal.example; 10.* ,nas")));

        Assert.That(proxy!.IsBypassed(new Uri("https://files.internal.example/dav")), Is.True);
        Assert.That(proxy.IsBypassed(new Uri("http://10.1.2.3:8080/")), Is.True);
        Assert.That(proxy.IsBypassed(new Uri("https://nas:5006/")), Is.True);
        Assert.That(proxy.IsBypassed(new Uri("https://internal.example.com/")), Is.False);
        Assert.That(proxy.IsBypassed(new Uri("https://nas.example.com/")), Is.False);
        Assert.That(((WebProxy)proxy).BypassProxyOnLocal, Is.False);
    }

    [TestCase("http://localhost:8200/api/v1/serverstate")]
    [TestCase("http://127.0.0.1:8200/")]
    [TestCase("https://[::1]:8200/")]
    public void ThisComputerIsReachedDirectly(string address)
    {
        var proxy = HttpProxySettings.CreateProxy(Options((HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128")));
        Assert.That(proxy!.IsBypassed(new Uri(address)), Is.True);
    }

    [Test]
    public void LocalBypassesLocalAddresses()
    {
        var proxy = (WebProxy)HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_BYPASS_OPTION, "<local>")))!;

        Assert.That(proxy.BypassProxyOnLocal, Is.True);
        Assert.That(proxy.IsBypassed(new Uri("http://nas/")), Is.True);
        Assert.That(proxy.IsBypassed(new Uri("https://example.com/")), Is.False);
    }

    [Test]
    public void TheCredentialsAreGiven()
    {
        var proxy = HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_USERNAME_OPTION, @"CORP\jane"),
            (HttpProxySettings.HTTP_PROXY_PASSWORD_OPTION, "pass word")));

        var credential = proxy!.Credentials!.GetCredential(new Uri("http://proxy.example.com:3128"), "Basic");
        Assert.That(credential!.Domain, Is.EqualTo("CORP"));
        Assert.That(credential.UserName, Is.EqualTo("jane"));
        Assert.That(credential.Password, Is.EqualTo("pass word"));
    }

    [Test]
    public void TheAccountOfTheServerCanSignIn()
    {
        var proxy = (WebProxy)HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION, "true")))!;

        Assert.That(proxy.UseDefaultCredentials, Is.True);
    }

    [Test]
    public void OptionsThatDoNotFitTogetherAreRejected()
    {
        Assert.Throws<UserInformationException>(() => HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_BYPASS_OPTION, "*.example.com"))), "Options without an address");
        Assert.Throws<UserInformationException>(() => HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_PASSWORD_OPTION, "secret"))), "A password without a username");
        Assert.Throws<UserInformationException>(() => HttpProxySettings.CreateProxy(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, "http://proxy.example.com:3128"),
            (HttpProxySettings.HTTP_PROXY_USERNAME_OPTION, "jane"),
            (HttpProxySettings.HTTP_PROXY_USE_DEFAULT_CREDENTIALS_OPTION, "true"))), "Both kinds of credentials");
    }

    [Test]
    public async Task AHandlerMadeLaterConnectsThroughTheProxyAndSignsIn()
    {
        using var fake = new FakeProxy(requireBasicAuth: true);
        Assert.That(HttpProxySettings.Apply(Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, $"http://127.0.0.1:{fake.Port}"),
            (HttpProxySettings.HTTP_PROXY_USERNAME_OPTION, "jane"),
            (HttpProxySettings.HTTP_PROXY_PASSWORD_OPTION, "secret"))), Is.True);

        // Made the way the destinations make their clients
        using var client = new HttpClient(new HttpClientHandler());
        Assert.That(await client.GetStringAsync("http://destination.invalid/folder"), Is.EqualTo("ok"));

        Assert.That(fake.RequestLines, Has.Some.EqualTo("GET http://destination.invalid/folder HTTP/1.1"));
        Assert.That(fake.Authorizations, Has.Some.EqualTo("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("jane:secret"))));
    }

    [Test]
    public async Task AProcessStartedLaterGetsTheProxy()
    {
        using var fake = new FakeProxy(requireBasicAuth: false);
        var options = Options(
            (HttpProxySettings.HTTP_PROXY_OPTION, $"http://127.0.0.1:{fake.Port}"),
            (HttpProxySettings.HTTP_PROXY_BYPASS_OPTION, "nas"));
        HttpProxySettings.Apply(options);

        var environment = new Dictionary<string, string?>();
        HttpProxySettings.CopyToEnvironment(environment);
        Assert.That(environment.Values, Is.EquivalentTo(options.Values));

        // The started process sees the variables and nothing else of this one
        HttpClient.DefaultProxy = _previousProxy!;
        HttpProxySettings.ResetApplied();
        try
        {
            foreach (var (key, value) in environment)
                Environment.SetEnvironmentVariable(key, value);

            Assert.That(HttpProxySettings.ApplyFromEnvironment(), Is.True);
            Assert.That(environment.Keys.Select(Environment.GetEnvironmentVariable), Is.All.Null, "The variables should not reach the programs the process starts");

            using var client = new HttpClient(new HttpClientHandler());
            Assert.That(await client.GetStringAsync("http://destination.invalid/"), Is.EqualTo("ok"));
            Assert.That(fake.RequestLines, Has.Some.EqualTo("GET http://destination.invalid/ HTTP/1.1"));
            Assert.That(HttpClient.DefaultProxy.IsBypassed(new Uri("http://nas/")), Is.True);
        }
        finally
        {
            foreach (var key in environment.Keys)
                Environment.SetEnvironmentVariable(key, null);
        }
    }

    [Test]
    public void WithoutVariablesTheProcessKeepsTheProxyOfTheSystem()
    {
        Assert.That(HttpProxySettings.ApplyFromEnvironment(), Is.False);
        Assert.That(HttpClient.DefaultProxy, Is.SameAs(_previousProxy));
    }

    [Test]
    public void TheServerAcceptsTheOptions()
    {
        var names = Duplicati.Server.Program.SupportedCommands.Select(x => x.Name).ToArray();
        Assert.That(names, Is.SupersetOf(HttpProxySettings.CommandLineArguments.Select(x => x.Name)));
        Assert.That(HttpProxySettings.CommandLineArguments.Single(x => x.Name == HttpProxySettings.HTTP_PROXY_PASSWORD_OPTION).Type,
            Is.EqualTo(CommandLineArgument.ArgumentType.Password));
    }
}

/// <summary>
/// A proxy on the loopback interface that records the requests and answers each with "ok",
/// or first with 407 when it asks for basic authentication
/// </summary>
internal sealed class FakeProxy : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _requireBasicAuth;
    private readonly List<string> _requestLines = [];
    private readonly List<string> _authorizations = [];

    public IReadOnlyList<string> RequestLines { get { lock (_requestLines) return _requestLines.ToList(); } }
    public IReadOnlyList<string> Authorizations { get { lock (_requestLines) return _authorizations.ToList(); } }
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeProxy(bool requireBasicAuth)
    {
        _requireBasicAuth = requireBasicAuth;
        _listener.Start();
        _ = Task.Run(AcceptAsync);
    }

    private async Task AcceptAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_stop.Token).ConfigureAwait(false); }
            catch { return; }
            _ = Task.Run(() => ServeAsync(client));
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var _ = client;
        var stream = client.GetStream();
        var buffer = new byte[16 * 1024];
        var text = new StringBuilder();
        while (!text.ToString().Contains("\r\n\r\n"))
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                return;
            text.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        const string header = "Proxy-Authorization:";
        var lines = text.ToString().Split("\r\n");
        var authorization = lines.FirstOrDefault(x => x.StartsWith(header, StringComparison.OrdinalIgnoreCase))?[header.Length..].Trim();
        lock (_requestLines)
        {
            _requestLines.Add(lines[0]);
            if (authorization != null)
                _authorizations.Add(authorization);
        }

        var answer = _requireBasicAuth && authorization == null
            ? "HTTP/1.1 407 Proxy Authentication Required\r\nProxy-Authenticate: Basic realm=\"test\"\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
            : "HTTP/1.1 200 OK\r\nContent-Length: 2\r\nConnection: close\r\n\r\nok";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer)).ConfigureAwait(false);
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
    }
}
