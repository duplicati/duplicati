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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Covers FTPS with the Bouncy Castle TLS implementation on a server that does not resume TLS sessions.
    /// </summary>
    [TestFixture]
    public class FtpBouncyCastleTests
    {
        /// <summary>
        /// The server does not resume the session of the control connection and does not ask for it either.
        /// The client used to give up on the first data connection, so nothing could be listed or transferred.
        /// </summary>
        [Test]
        public async Task TransfersWithoutSessionResumption()
        {
            using var server = new FtpsServer();
            using var backend = new FTP($"ftp://127.0.0.1:{server.Port}/", Options());
            var content = RandomNumberGenerator.GetBytes(200_000);

            using (var source = new MemoryStream(content))
                await backend.PutAsync("file.bin", source, CancellationToken.None);

            var names = new List<string>();
            await foreach (var entry in backend.ListAsync(CancellationToken.None))
                names.Add(entry.Name);

            using var target = new MemoryStream();
            await backend.GetAsync("file.bin", target, CancellationToken.None);

            Assert.Multiple(() =>
            {
                Assert.That(names, Is.EqualTo(new[] { "file.bin" }));
                Assert.That(target.ToArray(), Is.EqualTo(content));
                Assert.That(server.DataProtocols, Is.Not.Empty.And.All.EqualTo(SslProtocols.Tls12));
            });
        }

        /// <summary>
        /// A data connection that does not resume the session makes a full handshake,
        /// so its certificate has to be checked as well
        /// </summary>
        [TestCase(false)]
        [TestCase(true)]
        public async Task ChecksTheCertificateOfADataConnection(bool otherCertificate)
        {
            using var server = new FtpsServer(otherCertificate);
            var options = Options();
            options.Remove("accept-any-ssl-certificate");
            options["accept-specified-ssl-hash"] = server.CertificateHash;
            // The client waits for another reply after it refused the certificate
            options["list-timeout"] = "3s";
            using var backend = new FTP($"ftp://127.0.0.1:{server.Port}/", options);

            var failed = false;
            try
            {
                await foreach (var _ in backend.ListAsync(CancellationToken.None)) { }
            }
            catch (Exception)
            {
                failed = true;
            }

            Assert.Multiple(() =>
            {
                Assert.That(server.LoggedIn, Is.True, "the certificate of the control connection is accepted");
                Assert.That(failed, Is.EqualTo(otherCertificate));
                Assert.That(server.RefusedDataConnections, otherCertificate ? Is.GreaterThan(0) : Is.EqualTo(0));
                Assert.That(server.DataProtocols, otherCertificate ? Is.Empty : Is.Not.Empty);
            });
        }

        private static Dictionary<string, string?> Options() => new()
        {
            ["auth-username"] = "tester",
            ["auth-password"] = "fake-ftp-pass-1",
            ["ftp-data-connection-type"] = "PASV",
            ["ftp-encryption-mode"] = "Explicit",
            ["ftp-tls-implementation"] = "BouncyCastle",
            ["accept-any-ssl-certificate"] = "true",
        };

        /// <summary>
        /// A minimal FTPS server with explicit TLS that keeps the files in memory and never resumes a TLS session
        /// </summary>
        private sealed class FtpsServer : IDisposable
        {
            private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
            private readonly CancellationTokenSource _cts = new();
            private readonly X509Certificate2 _certificate = CreateCertificate();
            private readonly X509Certificate2 _dataCertificate;
            private int _refusedDataConnections;

            public ConcurrentDictionary<string, byte[]> Files { get; } = new();
            public ConcurrentQueue<SslProtocols> DataProtocols { get; } = new();
            public bool LoggedIn { get; private set; }
            public int RefusedDataConnections => _refusedDataConnections;
            public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
            public string CertificateHash => _certificate.GetCertHashString();

            public FtpsServer(bool otherDataCertificate = false)
            {
                _dataCertificate = otherDataCertificate ? CreateCertificate() : _certificate;
                _listener.Start();
                _ = AcceptAsync();
            }

            private static X509Certificate2 CreateCertificate()
            {
                using var rsa = RSA.Create(2048);
                var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
                // Windows cannot use the key of a certificate that was not loaded from a file
                return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);
            }

            private async Task<SslStream> SecureAsync(Stream stream, X509Certificate2 certificate)
            {
                var secured = new SslStream(stream);
                await secured.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = certificate,
                    EnabledSslProtocols = SslProtocols.Tls12,
                    AllowTlsResume = false,
                }, _cts.Token).ConfigureAwait(false);
                return secured;
            }

            private async Task AcceptAsync()
            {
                try
                {
                    while (true)
                        _ = ServeAsync(await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false));
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException) { }
            }

            private async Task ServeAsync(TcpClient client)
            {
                using var _ = client;
                Stream stream = client.GetStream();
                var reader = new StreamReader(stream, Encoding.ASCII);
                TcpListener? passive = null;

                Task ReplyAsync(string reply) => stream.WriteAsync(Encoding.ASCII.GetBytes(reply + "\r\n"), _cts.Token).AsTask();

                async Task TransferAsync(Func<Stream, Task> transfer)
                {
                    await ReplyAsync("150 Opening data connection").ConfigureAwait(false);
                    try
                    {
                        using var data = await passive!.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                        await using var secured = await SecureAsync(data.GetStream(), _dataCertificate).ConfigureAwait(false);
                        await transfer(secured).ConfigureAwait(false);
                        await secured.ShutdownAsync().ConfigureAwait(false);
                        DataProtocols.Enqueue(secured.SslProtocol);
                    }
                    catch (Exception ex) when (ex is IOException or AuthenticationException)
                    {
                        Interlocked.Increment(ref _refusedDataConnections);
                        await ReplyAsync("426 Data connection failed").ConfigureAwait(false);
                        return;
                    }
                    await ReplyAsync("226 Transfer complete").ConfigureAwait(false);
                }

                try
                {
                    await ReplyAsync("220 Test server").ConfigureAwait(false);
                    while (await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false) is { } line)
                    {
                        var parts = line.Split(' ', 2);
                        var name = (parts.Length > 1 ? parts[1] : string.Empty).TrimStart('/');
                        switch (parts[0].ToUpperInvariant())
                        {
                            case "AUTH":
                                await ReplyAsync("234 Starting TLS").ConfigureAwait(false);
                                stream = await SecureAsync(stream, _certificate).ConfigureAwait(false);
                                reader = new StreamReader(stream, Encoding.ASCII);
                                break;
                            case "USER":
                                await ReplyAsync("331 Password required").ConfigureAwait(false);
                                break;
                            case "PASS":
                                LoggedIn = true;
                                await ReplyAsync("230 Logged in").ConfigureAwait(false);
                                break;
                            case "FEAT":
                                await ReplyAsync("211-Features:\r\n MLST type*;size*;modify*;\r\n SIZE\r\n211 End").ConfigureAwait(false);
                                break;
                            case "SYST":
                                await ReplyAsync("215 UNIX Type: L8").ConfigureAwait(false);
                                break;
                            case "PWD":
                                await ReplyAsync("257 \"/\" is the current directory").ConfigureAwait(false);
                                break;
                            case "CWD":
                            case "TYPE":
                            case "OPTS":
                            case "NOOP":
                            case "PBSZ":
                            case "PROT":
                                await ReplyAsync("200 OK").ConfigureAwait(false);
                                break;
                            case "PASV":
                                passive?.Stop();
                                passive = new TcpListener(IPAddress.Loopback, 0);
                                passive.Start();
                                var port = ((IPEndPoint)passive.LocalEndpoint).Port;
                                await ReplyAsync($"227 Entering Passive Mode (127,0,0,1,{port / 256},{port % 256})").ConfigureAwait(false);
                                break;
                            case "SIZE":
                                await ReplyAsync(Files.TryGetValue(name, out var sized) ? $"213 {sized.Length}" : "550 No such file").ConfigureAwait(false);
                                break;
                            case "MLSD":
                                var listing = string.Concat(Files.Select(x => $"type=file;size={x.Value.Length};modify=20260101000000; {x.Key}\r\n"));
                                await TransferAsync(data => data.WriteAsync(Encoding.ASCII.GetBytes(listing), _cts.Token).AsTask()).ConfigureAwait(false);
                                break;
                            case "STOR":
                                await TransferAsync(async data =>
                                {
                                    using var received = new MemoryStream();
                                    await data.CopyToAsync(received, _cts.Token).ConfigureAwait(false);
                                    Files[name] = received.ToArray();
                                }).ConfigureAwait(false);
                                break;
                            case "RETR":
                                await TransferAsync(data => data.WriteAsync(Files[name], _cts.Token).AsTask()).ConfigureAwait(false);
                                break;
                            case "QUIT":
                                await ReplyAsync("221 Bye").ConfigureAwait(false);
                                return;
                            default:
                                await ReplyAsync("502 Command not implemented").ConfigureAwait(false);
                                break;
                        }
                    }
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException or AuthenticationException or SocketException) { }
                finally
                {
                    passive?.Stop();
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _listener.Stop();
                _certificate.Dispose();
                _dataCertificate.Dispose();
                _cts.Dispose();
            }
        }
    }
}
