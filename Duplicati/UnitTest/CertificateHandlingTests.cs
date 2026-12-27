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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Duplicati.Library.Certificates;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Library.Utility;
using Duplicati.Server.Database;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests what is left on the machine by the certificates, and how a certificate is accepted by its hash
/// </summary>
[TestFixture]
[Category("Certificates")]
public class CertificateHandlingTests
{
    private DateTimeOffset m_testStart;

    [SetUp]
    public void SetUp() => m_testStart = DateTimeOffset.UtcNow;

    [TearDown]
    public void TearDown() => TestUtils.RemovePersistedGeneratedCertificates(m_testStart);

    /// <summary>
    /// Windows stores the private key of a loaded certificate in a file
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static string GetKeyFile(X509Certificate2 certificate)
    {
        using var key = (ECDsaCng)certificate.GetECDsaPrivateKey()!;
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Crypto", "Keys", key.Key.UniqueName!);
    }

    [Test]
    [Platform("Win")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void PrivateKeysAreNotLeftOnTheMachine()
    {
        var ca = CertificateGenerator.GenerateCACertificate();
        var server = CertificateGenerator.GenerateServerCertificate(ca.Certificate, ca.PrivateKey, ["localhost"]);
        var bundle = CertificateGenerator.CreatePfxBundle(server, ca, "password");
        var loaded = Library.Utility.Utility.LoadPfxCertificate(bundle, "password");

        var certificates = loaded.Where(x => x.HasPrivateKey).Append(ca.Certificate).Append(server.Certificate).ToList();
        Assert.That(certificates, Has.Count.EqualTo(3));
        var files = certificates.Select(GetKeyFile).ToList();
        Assert.That(files, Has.All.Exist, "The keys are expected to be in files while the certificates are used");

        foreach (var certificate in certificates)
            certificate.Dispose();
        var left = files.Where(File.Exists).ToList();
        foreach (var file in left)
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        Assert.That(left, Is.Empty);
    }

    /// <summary>
    /// The server keeps the certificate it uses, and a renewal replaces it
    /// </summary>
    [Test]
    [Platform("Win")]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task ServerSettingsReleaseThePrivateKeys()
    {
        using var folder = new TempFolder();
        var database = Path.Combine(folder, "server.sqlite");
        var files = new List<string>();
        var db = await SQLiteLoader.LoadConnectionAsync(database);
        DatabaseUpgrader.UpgradeDatabase(db, database, typeof(DatabaseSchemaMarker));
        using (var connection = new Connection(db, true, null, folder, () => { }))
        {
            for (var i = 0; i < 2; i++)
            {
                var ca = CertificateGenerator.GenerateCACertificate();
                var server = CertificateGenerator.GenerateServerCertificate(ca.Certificate, ca.PrivateKey, ["localhost"]);
                connection.ApplicationSettings.ServerSSLCertificate = [server.Certificate];
                ca.Certificate.Dispose();
                server.Certificate.Dispose();

                var used = connection.ApplicationSettings.ServerSSLCertificate!.First(x => x.HasPrivateKey);
                files.Add(GetKeyFile(used));
                Assert.That(files, Has.All.Exist, "A replaced certificate can still be in use");
            }
        }

        var left = files.Where(File.Exists).ToList();
        foreach (var file in left)
        {
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
        }
        Assert.That(files.Distinct().Count(), Is.EqualTo(2));
        Assert.That(left, Is.Empty);
    }

    /// <summary>
    /// The certificate is used for as long as the server runs, and the garbage collector must not remove its key
    /// </summary>
    [Test]
    public async Task LoadedCertificateServesConnections()
    {
        var ca = CertificateGenerator.GenerateCACertificate();
        var server = CertificateGenerator.GenerateServerCertificate(ca.Certificate, ca.PrivateKey, ["localhost"]);
        var bundle = CertificateGenerator.CreatePfxBundle(server, ca, "password");
        server.Certificate.Dispose();
        ca.Certificate.Dispose();

        var context = LoadContext(bundle);
        for (var i = 0; i < 3; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();

            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            using var client = new TcpClient();
            var accept = listener.AcceptTcpClientAsync();
            await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
            using var accepted = await accept;
            await using var serverStream = new SslStream(accepted.GetStream());
            await using var clientStream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
            await Task.WhenAll(
                serverStream.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = context }),
                clientStream.AuthenticateAsClientAsync("localhost")).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.That(clientStream.RemoteCertificate!.Subject, Does.Contain("Duplicati Server"));
        }
    }

    private static SslStreamCertificateContext LoadContext(byte[] bundle)
    {
        var loaded = Library.Utility.Utility.LoadPfxCertificate(bundle, "password");
        return SslStreamCertificateContext.Create(loaded.First(x => x.HasPrivateKey), loaded);
    }
}
