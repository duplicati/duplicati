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
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Modules.Builtin;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The XMPP report signed in on a connection that was not encrypted when the server did not offer
/// encryption, which is also what a client sees when someone on the network removes the offer.
/// The password is now only sent on an encrypted connection.
/// </summary>
public class SendJabberMessageEncryptionTests
{
    private const string Password = "xmpp-account-password-value";
    private const string StreamHeader = "<?xml version='1.0'?><stream:stream xmlns='jabber:client' xmlns:stream='http://etherx.jabber.org/streams' id='test' from='127.0.0.1' version='1.0'>";
    private const string Mechanisms = "<mechanisms xmlns='urn:ietf:params:xml:ns:xmpp-sasl'><mechanism>PLAIN</mechanism></mechanisms>";

    /// <summary>
    /// The password as the PLAIN mechanism sends it
    /// </summary>
    private static string PlainResponse => Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0duplicati\0{Password}"));

    private static X509Certificate2 CreateServerCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=duplicati-test-xmpp", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pfx), null);
    }

    /// <summary>
    /// Reads from the stream until the text read so far contains the given text, or the client stops sending
    /// </summary>
    /// <returns>Everything that was read</returns>
    private static async Task<string> ReadUntilAsync(Stream stream, string text)
    {
        var buffer = new byte[4096];
        var received = new StringBuilder();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            while (!received.ToString().Contains(text, StringComparison.Ordinal))
            {
                var read = await stream.ReadAsync(buffer, timeout.Token);
                if (read == 0)
                    break;
                received.Append(Encoding.UTF8.GetString(buffer, 0, read));
            }
        }
        catch (Exception ex) when (ex is IOException || ex is OperationCanceledException || ex is ObjectDisposedException)
        {
            // The client closed the connection
        }

        return received.ToString();
    }

    /// <summary>
    /// Accepts one connection as an XMPP server and returns what the client sends after it is offered to sign in
    /// </summary>
    /// <param name="certificate">The certificate to offer encryption with, or null to not offer encryption</param>
    private static async Task<string> ServeOneClientAsync(TcpListener listener, X509Certificate2? certificate)
    {
        using var tcp = await listener.AcceptTcpClientAsync();
        Stream stream = tcp.GetStream();
        await ReadUntilAsync(stream, ">");

        SslStream? ssl = null;
        try
        {
            if (certificate != null)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(StreamHeader + "<stream:features><starttls xmlns='urn:ietf:params:xml:ns:xmpp-tls'/>" + Mechanisms + "</stream:features>"));
                await ReadUntilAsync(stream, "starttls");
                await stream.WriteAsync(Encoding.UTF8.GetBytes("<proceed xmlns='urn:ietf:params:xml:ns:xmpp-tls'/>"));
                stream = ssl = new SslStream(stream);
                await ssl.AuthenticateAsServerAsync(certificate);
                await ReadUntilAsync(stream, ">");
            }

            await stream.WriteAsync(Encoding.UTF8.GetBytes(StreamHeader + "<stream:features>" + Mechanisms + "</stream:features>"));
            return await ReadUntilAsync(stream, "</auth>");
        }
        catch (Exception ex) when (ex is IOException || ex is AuthenticationException)
        {
            return "";
        }
        finally
        {
            ssl?.Dispose();
        }
    }

    /// <summary>
    /// Sends a report through a test server
    /// </summary>
    /// <param name="offerEncryption">Whether the server offers an encrypted connection</param>
    /// <returns>What the client sent after it was offered to sign in</returns>
    private static async Task<string> SendReportAsync(bool offerEncryption)
    {
        using var certificate = CreateServerCertificate();
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var server = ServeOneClientAsync(listener, offerEncryption ? certificate : null);

            var module = new SendJabberMessage();
            module.Configure(new Dictionary<string, string?>
            {
                ["send-xmpp-to"] = "someone@127.0.0.1",
                ["send-xmpp-username"] = $"duplicati@127.0.0.1:{port}",
                ["send-xmpp-password"] = Password,
                ["send-xmpp-level"] = "all",
                ["send-xmpp-accept-any-ssl-certificate"] = "true"
            });
            var url = "file:///not-used";
            var paths = Array.Empty<string>();
            module.OnStart("Backup", ref url, ref paths);
            // The test server stops after the sign-in, so sending fails either way
            var send = Task.Run(() => module.OnFinish(null, new Exception("Simulated failure")));

            var sent = await server;
            listener.Stop();
            await Task.WhenAny(send, Task.Delay(TimeSpan.FromSeconds(10)));
            return sent;
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    [Category("Targeted")]
    public async Task ThePasswordIsNotSentWithoutEncryptionAsync()
    {
        var sent = await SendReportAsync(false);
        Assert.That(sent, Does.Not.Contain("<auth"), "the client must not sign in on a connection that is not encrypted");
        Assert.That(sent, Does.Not.Contain(PlainResponse));
    }

    [Test]
    [Category("Targeted")]
    public async Task ThePasswordIsSentOnAnEncryptedConnectionAsync()
        => Assert.That(await SendReportAsync(true), Does.Contain(PlainResponse));
}
