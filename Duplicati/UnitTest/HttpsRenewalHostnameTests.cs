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
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Duplicati.Library.Certificates;
using NUnit.Framework;
using ConfigureToolProgram = Duplicati.CommandLine.ConfigureTool.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// A server certificate is only valid for 90 days, so the names it was made for have to be in the renewed one
/// </summary>
[TestFixture]
[Category("HTTPSConfiguration")]
[NonParallelizable] // Redirects Console.Out
public class HttpsRenewalHostnameTests
{
    private const string HostName = "nas.example.lan";
    private const string HostAddress = "192.0.2.10";

    /// <summary>
    /// The time the test started, used to scope the certificate cleanup
    /// </summary>
    private DateTimeOffset _testStart;

    [SetUp]
    public void SetUp()
        => _testStart = DateTimeOffset.UtcNow;

    [TearDown]
    public void TearDown()
        => TestUtils.RemovePersistedGeneratedCertificates(_testStart);

    /// <summary>
    /// The renewal the server does by itself keeps the names of the certificate
    /// </summary>
    [Test]
    public void AutomaticRenewalKeepsTheNames()
    {
        var (caData, expiring) = CreateExpiringCertificate();

        var result = CertificateRenewalChecker.CheckAndRenewIfNeeded(true, expiring, caData);

        Assert.That(result.Renewed, Is.True, result.RenewalFailedReason);
        AssertHasNames(result.RenewedCertificate!, HostName, HostAddress, "localhost", "127.0.0.1", "::1");
    }

    /// <summary>
    /// Configuring HTTPS at the start of the server without giving names keeps the names of the certificate
    /// </summary>
    [Test]
    public void ConfiguringWithoutNamesKeepsTheNames()
    {
        var (caData, expiring) = CreateExpiringCertificate();

        var result = CertificateConfigurationHelper.EnsureCertificates(true, expiring, caData, skipTrustInstallation: true);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        AssertHasNames(result.ServerCertificate!, HostName, HostAddress);
    }

    /// <summary>
    /// Names that are given replace the names of the certificate
    /// </summary>
    [Test]
    public void ConfiguringWithNamesReplacesTheNames()
    {
        var (caData, expiring) = CreateExpiringCertificate();

        var result = CertificateConfigurationHelper.EnsureCertificates(true, expiring, caData, "other.example.lan", skipTrustInstallation: true);

        Assert.That(result.Success, Is.True, result.ErrorMessage);
        AssertHasNames(result.ServerCertificate!, "other.example.lan", "localhost");
        Assert.That(GetNames(result.ServerCertificate!), Has.No.Member(HostName));
    }

    /// <summary>
    /// The renew command of ConfigureTool keeps the names given to the generate command
    /// </summary>
    [Test]
    public async Task RenewCommandKeepsTheNamesAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        string dataFolder = folder;

        Assert.That((await RunAsync("https", "generate", "--no-trust", "--auto-create-database", "--hostnames", $"{HostName},{HostAddress}", "--datafolder", dataFolder)).ExitCode, Is.EqualTo(0));
        var renew = await RunAsync("https", "renew", "--datafolder", dataFolder);
        Assert.That(renew.ExitCode, Is.EqualTo(0), renew.Output);

        var show = await RunAsync("https", "show", "--datafolder", dataFolder);
        Assert.That(show.Output, Does.Match($"DNS names: .*{HostName}"));
        Assert.That(show.Output, Does.Match($"IP addresses: .*{HostAddress}"));
    }

    /// <summary>
    /// Runs ConfigureTool
    /// </summary>
    /// <param name="args">The arguments</param>
    /// <returns>The exit code and what was written to the console</returns>
    private static async Task<(int ExitCode, string Output)> RunAsync(params string[] args)
    {
        var originalOut = Console.Out;
        var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            return (await ConfigureToolProgram.MainAsync(args), output.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    /// <summary>
    /// Creates a CA and a server certificate that expires in 10 days
    /// </summary>
    private static (CACertificateData CaData, X509Certificate2Collection ServerCertificate) CreateExpiringCertificate()
    {
        var ca = CertificateGenerator.GenerateCACertificate();
        const string password = "renewal-test";
        var (caCertificate, caKey) = CertificateStorageHelper.SerializeCACertificatePair(ca, password);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Expiring", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddDnsName(HostName);
        names.AddIpAddress(IPAddress.Parse(HostAddress));
        request.CertificateExtensions.Add(names.Build());

        using var issuer = ca.Certificate.HasPrivateKey ? null : ca.Certificate.CopyWithPrivateKey(ca.PrivateKey);
        using var certificate = request.Create(issuer ?? ca.Certificate, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(10), [1, 2, 3, 4]);
        using var withKey = certificate.CopyWithPrivateKey(key);

        return (
            new CACertificateData { CACertificate = caCertificate, CAKey = caKey, CAPassword = password },
            X509CertificateLoader.LoadPkcs12Collection(withKey.Export(X509ContentType.Pfx, password), password, X509KeyStorageFlags.Exportable)
        );
    }

    /// <summary>
    /// Asserts that a certificate is valid for the names
    /// </summary>
    private static void AssertHasNames(ServerCertificateData certificate, params string[] expected)
        => Assert.That(GetNames(certificate), Is.SupersetOf(expected).And.Unique);

    /// <summary>
    /// Gets the DNS names and IP addresses a certificate is valid for
    /// </summary>
    private static string[] GetNames(ServerCertificateData certificate)
    {
        using var loaded = X509CertificateLoader.LoadPkcs12Collection(Convert.FromBase64String(certificate.ServerCertificate), certificate.Password)
            .Single(x => x.HasPrivateKey);
        var names = loaded.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        return [.. names.EnumerateDnsNames(), .. names.EnumerateIPAddresses().Select(x => x.ToString())];
    }
}
