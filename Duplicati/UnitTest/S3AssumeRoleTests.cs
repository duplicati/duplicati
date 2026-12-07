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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The S3 backend could only use the access key it was given, not a role assumed through STS (#2504)
/// </summary>
[TestFixture]
public class S3AssumeRoleTests
{
    private const string TemporaryKeyId = "ASIATEMPKEY";
    private const string SessionToken = "temp-session-token";
    private const string RoleArn = "arn:aws:iam::123456789012:role/backup";

    /// <summary>
    /// Answers AssumeRole on /sts/ with temporary credentials, and a bucket listing on everything else.
    /// Records what each side was sent.
    /// </summary>
    private sealed class FakeAws : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;

        public int Port { get; }
        public TimeSpan CredentialLifetime { get; set; } = TimeSpan.FromHours(1);
        public ConcurrentQueue<string> StsBodies { get; } = new();
        public ConcurrentQueue<string?> StsAuthorizations { get; } = new();
        public ConcurrentQueue<(string? Authorization, string? SecurityToken)> S3Requests { get; } = new();

        public FakeAws()
        {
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

                string body;
                if ((context.Request.RawUrl ?? "").StartsWith("/sts/", StringComparison.Ordinal))
                {
                    string stsBody;
                    using (var reader = new StreamReader(context.Request.InputStream))
                        stsBody = Uri.UnescapeDataString((await reader.ReadToEndAsync().ConfigureAwait(false)).Replace('+', ' '));
                    StsBodies.Enqueue(stsBody);
                    StsAuthorizations.Enqueue(context.Request.Headers["Authorization"]);
                    var action = stsBody.Contains("Action=AssumeRoleWithWebIdentity", StringComparison.Ordinal) ? "AssumeRoleWithWebIdentity" : "AssumeRole";
                    // ':' in a custom format is the culture's time separator, so the format must not follow the current culture
                    var expiration = DateTime.UtcNow.Add(CredentialLifetime).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                    body =
                        $"<{action}Response xmlns=\"https://sts.amazonaws.com/doc/2011-06-15/\"><{action}Result>" +
                        $"<Credentials><AccessKeyId>{TemporaryKeyId}</AccessKeyId><SecretAccessKey>temp-secret</SecretAccessKey>" +
                        $"<SessionToken>{SessionToken}</SessionToken><Expiration>{expiration}</Expiration></Credentials>" +
                        "<AssumedRoleUser><Arn>arn:aws:sts::123456789012:assumed-role/backup/duplicati</Arn><AssumedRoleId>AROATEST:duplicati</AssumedRoleId></AssumedRoleUser>" +
                        $"</{action}Result><ResponseMetadata><RequestId>1</RequestId></ResponseMetadata></{action}Response>";
                }
                else
                {
                    S3Requests.Enqueue((context.Request.Headers["Authorization"], context.Request.Headers["x-amz-security-token"]));
                    body =
                        "<?xml version=\"1.0\" encoding=\"UTF-8\"?>" +
                        "<ListBucketResult xmlns=\"http://s3.amazonaws.com/doc/2006-03-01/\">" +
                        "<Name>test-bucket</Name><Prefix>pfx/</Prefix><KeyCount>0</KeyCount><MaxKeys>1000</MaxKeys>" +
                        "<IsTruncated>false</IsTruncated></ListBucketResult>";
                }

                var bytes = Encoding.UTF8.GetBytes(body);
                context.Response.ContentType = "text/xml";
                context.Response.StatusCode = 200;
                await context.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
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

    private static Dictionary<string, string?> CreateOptions(FakeAws server, Dictionary<string, string?> extraOptions)
    {
        var options = new Dictionary<string, string?>
        {
            ["aws-access-key-id"] = "test-access-key",
            ["aws-secret-access-key"] = "test-secret-key",
            ["s3-server-name"] = $"localhost:{server.Port}",
            ["use-ssl"] = "false",
            ["s3-client"] = "aws",
            ["s3-sts-endpoint"] = $"http://localhost:{server.Port}/sts/"
        };
        foreach (var kv in extraOptions)
            options[kv.Key] = kv.Value;
        return options;
    }

    private static async Task ListAsync(Dictionary<string, string?> options)
    {
        using var backend = new S3("s3://test-bucket/pfx", options);
        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
    }

    [Test]
    [Category("Backend")]
    public async Task RequestsAreSignedWithTheAssumedRole()
    {
        using var server = new FakeAws();
        await ListAsync(CreateOptions(server, new() { ["s3-assume-role-arn"] = RoleArn })).ConfigureAwait(false);

        Assert.That(server.StsBodies, Has.Count.EqualTo(1));
        var sts = server.StsBodies.Single();
        Assert.That(sts, Does.Contain("Action=AssumeRole"));
        Assert.That(sts, Does.Contain("RoleArn=" + RoleArn));
        Assert.That(sts, Does.Contain("RoleSessionName=duplicati"));

        Assert.That(server.S3Requests, Is.Not.Empty);
        foreach (var (authorization, securityToken) in server.S3Requests)
        {
            Assert.That(authorization, Does.Contain($"Credential={TemporaryKeyId}/"));
            Assert.That(securityToken, Is.EqualTo(SessionToken));
        }
    }

    [Test]
    [Category("Backend")]
    public async Task TheSessionNameAndExternalIdAreSent()
    {
        using var server = new FakeAws();
        await ListAsync(CreateOptions(server, new()
        {
            ["s3-assume-role-arn"] = RoleArn,
            ["s3-assume-role-session-name"] = "nightly",
            ["s3-assume-role-external-id"] = "shared-secret"
        })).ConfigureAwait(false);

        var sts = server.StsBodies.Single();
        Assert.That(sts, Does.Contain("RoleSessionName=nightly"));
        Assert.That(sts, Does.Contain("ExternalId=shared-secret"));
    }

    /// <summary>
    /// The temporary credentials expire, so a long backup asks for new ones before they do
    /// </summary>
    [Test]
    [Category("Backend")]
    public async Task CredentialsAboutToExpireAreRequestedAgain()
    {
        using var server = new FakeAws { CredentialLifetime = TimeSpan.FromMinutes(1) };
        using var backend = new S3("s3://test-bucket/pfx", CreateOptions(server, new() { ["s3-assume-role-arn"] = RoleArn }));

        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);

        // Within the last minutes every request asks again, so the count is not fixed
        Assert.That(server.StsBodies, Has.Count.GreaterThanOrEqualTo(2));
    }

    [Test]
    [Category("Backend")]
    public async Task CredentialsThatStayValidAreReused()
    {
        using var server = new FakeAws();
        using var backend = new S3("s3://test-bucket/pfx", CreateOptions(server, new() { ["s3-assume-role-arn"] = RoleArn }));

        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);

        Assert.That(server.StsBodies, Has.Count.EqualTo(1));
    }

    [Test]
    [Category("Backend")]
    public async Task WithoutARoleTheAccessKeyIsUsed()
    {
        using var server = new FakeAws();
        await ListAsync(CreateOptions(server, [])).ConfigureAwait(false);

        Assert.That(server.StsBodies, Is.Empty);
        Assert.That(server.S3Requests, Is.Not.Empty);
        foreach (var (authorization, securityToken) in server.S3Requests)
        {
            Assert.That(authorization, Does.Contain("Credential=test-access-key/"));
            Assert.That(securityToken, Is.Null);
        }
    }

    /// <summary>
    /// A role could only be assumed with an access key, not with an OpenID Connect token (#4199)
    /// </summary>
    private static Dictionary<string, string?> CreateWebIdentityOptions(FakeAws server, string tokenFile)
    {
        var options = CreateOptions(server, new()
        {
            ["s3-assume-role-arn"] = RoleArn,
            ["s3-web-identity-token-file"] = tokenFile
        });
        options.Remove("aws-access-key-id");
        options.Remove("aws-secret-access-key");
        return options;
    }

    [Test]
    [Category("Backend")]
    public async Task TheRoleIsAssumedWithTheWebIdentityTokenWithoutAnAccessKey()
    {
        using var server = new FakeAws();
        using var tempFolder = new Duplicati.Library.Utility.TempFolder();
        var tokenFile = Path.Combine(tempFolder, "token");
        System.IO.File.WriteAllText(tokenFile, "header.payload.signature\n");

        await ListAsync(CreateWebIdentityOptions(server, tokenFile)).ConfigureAwait(false);

        var sts = server.StsBodies.Single();
        Assert.That(sts, Does.Contain("Action=AssumeRoleWithWebIdentity"));
        Assert.That(sts, Does.Contain("RoleArn=" + RoleArn));
        Assert.That(sts, Does.Contain("RoleSessionName=duplicati"));
        Assert.That(sts, Does.Contain("WebIdentityToken=header.payload.signature&").Or.EndWith("WebIdentityToken=header.payload.signature"));
        Assert.That(server.StsAuthorizations.Single(), Is.Null, "the call with the token is not signed");

        Assert.That(server.S3Requests, Is.Not.Empty);
        foreach (var (authorization, securityToken) in server.S3Requests)
        {
            Assert.That(authorization, Does.Contain($"Credential={TemporaryKeyId}/"));
            Assert.That(securityToken, Is.EqualTo(SessionToken));
        }
    }

    [Test]
    [Category("Backend")]
    public async Task TheTokenFileIsReadAgainWhenTheCredentialsAreRenewed()
    {
        using var server = new FakeAws { CredentialLifetime = TimeSpan.FromMinutes(1) };
        using var tempFolder = new Duplicati.Library.Utility.TempFolder();
        var tokenFile = Path.Combine(tempFolder, "token");
        System.IO.File.WriteAllText(tokenFile, "first-token");
        using var backend = new S3("s3://test-bucket/pfx", CreateWebIdentityOptions(server, tokenFile));

        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);
        System.IO.File.WriteAllText(tokenFile, "second-token");
        await backend.ListAsync(CancellationToken.None).ToListAsync().ConfigureAwait(false);

        Assert.That(server.StsBodies.First(), Does.Contain("WebIdentityToken=first-token"));
        Assert.That(server.StsBodies.Last(), Does.Contain("WebIdentityToken=second-token"));
    }

    [Test]
    [Category("Backend")]
    public void AnEmptyTokenFileIsReported()
    {
        using var server = new FakeAws();
        using var tempFolder = new Duplicati.Library.Utility.TempFolder();
        var tokenFile = Path.Combine(tempFolder, "token");
        System.IO.File.WriteAllText(tokenFile, "  \n");

        var ex = Assert.CatchAsync(() => ListAsync(CreateWebIdentityOptions(server, tokenFile)));
        Assert.That(FindUserInformation(ex)?.HelpID, Is.EqualTo("S3WebIdentityTokenFileEmpty"));
        Assert.That(server.StsBodies, Is.Empty);
    }

    [Test]
    [Category("Backend")]
    public void AMissingTokenFileIsReported()
    {
        using var server = new FakeAws();
        using var tempFolder = new Duplicati.Library.Utility.TempFolder();

        var ex = Assert.CatchAsync(() => ListAsync(CreateWebIdentityOptions(server, Path.Combine(tempFolder, "missing"))));
        Assert.That(FindUserInformation(ex)?.HelpID, Is.EqualTo("S3WebIdentityTokenFileRead"));
    }

    [Test]
    [Category("Backend")]
    public void ATokenFileWithoutARoleIsRefused()
    {
        using var server = new FakeAws();
        var options = CreateOptions(server, new() { ["s3-web-identity-token-file"] = "token" });

        var ex = Assert.Throws<UserInformationException>(() => new S3("s3://test-bucket/pfx", options).Dispose());
        Assert.That(ex!.HelpID, Is.EqualTo("S3WebIdentityTokenFileWithoutRole"));
    }

    [Test]
    [Category("Backend")]
    public void AnExternalIdWithATokenFileIsRefused()
    {
        using var server = new FakeAws();
        var options = CreateWebIdentityOptions(server, "token");
        options["s3-assume-role-external-id"] = "shared-secret";

        var ex = Assert.Throws<UserInformationException>(() => new S3("s3://test-bucket/pfx", options).Dispose());
        Assert.That(ex!.HelpID, Is.EqualTo("S3ExternalIdWithWebIdentity"));
    }

    [Test]
    [Category("Backend")]
    public void WithoutATokenFileTheAccessKeyIsStillRequired()
    {
        using var server = new FakeAws();
        var options = CreateOptions(server, new() { ["s3-assume-role-arn"] = RoleArn });
        options.Remove("aws-access-key-id");

        var ex = Assert.Throws<UserInformationException>(() => new S3("s3://test-bucket/pfx", options).Dispose());
        Assert.That(ex!.HelpID, Is.EqualTo("S3NoAmzUserID"));
    }

    /// <summary>
    /// Finds the user information in an exception, which the SDK may wrap
    /// </summary>
    private static UserInformationException? FindUserInformation(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
            if (ex is UserInformationException uie)
                return uie;
        return null;
    }
}
