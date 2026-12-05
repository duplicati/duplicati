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

using Amazon;
using Amazon.Runtime;
using Amazon.SecurityToken;
using Amazon.SecurityToken.Model;
using Duplicati.Library.Interface;

namespace Duplicati.Library.Backend;

/// <summary>
/// Credentials of a role assumed through STS, either with the given access key or with a web identity
/// token read from a file. The temporary credentials expire, so they are requested again before they do,
/// which keeps a long backup going.
/// </summary>
internal sealed class S3AssumeRoleCredentials : RefreshingAWSCredentials
{
    /// <summary>
    /// The default name of the role session
    /// </summary>
    public const string DEFAULT_SESSION_NAME = "duplicati";

    /// <summary>
    /// The region of the global STS endpoint
    /// </summary>
    private const string DEFAULT_STS_REGION = "us-east-1";

    /// <summary>
    /// The client that assumes the role
    /// </summary>
    private readonly AmazonSecurityTokenServiceClient m_sts;

    /// <summary>
    /// The ARN of the role
    /// </summary>
    private readonly string m_roleArn;

    /// <summary>
    /// The name of the role session
    /// </summary>
    private readonly string m_sessionName;

    /// <summary>
    /// The external id the role requires, if any
    /// </summary>
    private readonly string? m_externalId;

    /// <summary>
    /// The file with the web identity token, or <c>null</c> to assume the role with the access key
    /// </summary>
    private readonly string? m_webIdentityTokenFile;

    /// <summary>
    /// Creates the credentials of a role
    /// </summary>
    /// <param name="awsID">The access key id that assumes the role, not used with a web identity token</param>
    /// <param name="awsKey">The secret access key that assumes the role, not used with a web identity token</param>
    /// <param name="roleArn">The ARN of the role</param>
    /// <param name="sessionName">The name of the role session, or <c>null</c> for the default</param>
    /// <param name="externalId">The external id the role requires, if any</param>
    /// <param name="stsEndpoint">The URL of the STS endpoint, or <c>null</c> for AWS</param>
    /// <param name="region">The region to sign the STS requests for, if any</param>
    /// <param name="webIdentityTokenFile">The file with a web identity token to assume the role with, or <c>null</c> to use the access key</param>
    public S3AssumeRoleCredentials(string? awsID, string? awsKey, string roleArn, string? sessionName, string? externalId, string? stsEndpoint, string? region, string? webIdentityTokenFile = null)
    {
        var config = new AmazonSecurityTokenServiceConfig();
        var stsRegion = string.IsNullOrWhiteSpace(region) ? DEFAULT_STS_REGION : region;
        if (!string.IsNullOrWhiteSpace(stsEndpoint))
        {
            config.ServiceURL = stsEndpoint;
            config.AuthenticationRegion = stsRegion;
        }
        else
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(stsRegion);

        m_webIdentityTokenFile = string.IsNullOrWhiteSpace(webIdentityTokenFile) ? null : webIdentityTokenFile;
        // AssumeRoleWithWebIdentity is not signed: the token is what proves the identity
        m_sts = m_webIdentityTokenFile != null
            ? new AmazonSecurityTokenServiceClient(new AnonymousAWSCredentials(), config)
            : new AmazonSecurityTokenServiceClient(new BasicAWSCredentials(awsID, awsKey), config);
        m_roleArn = roleArn;
        m_sessionName = string.IsNullOrWhiteSpace(sessionName) ? DEFAULT_SESSION_NAME : sessionName;
        m_externalId = string.IsNullOrWhiteSpace(externalId) ? null : externalId;

        // Ask for new credentials a while before the old ones expire
        PreemptExpiryTime = TimeSpan.FromMinutes(5);
    }

    /// <inheritdoc/>
    protected override CredentialsRefreshState GenerateNewCredentials()
        => GenerateNewCredentialsAsync().GetAwaiter().GetResult();

    /// <inheritdoc/>
    protected override async Task<CredentialsRefreshState> GenerateNewCredentialsAsync()
    {
        Credentials credentials;
        if (m_webIdentityTokenFile == null)
        {
            var response = await m_sts.AssumeRoleAsync(new AssumeRoleRequest
            {
                RoleArn = m_roleArn,
                RoleSessionName = m_sessionName,
                ExternalId = m_externalId
            }).ConfigureAwait(false);
            credentials = response.Credentials;
        }
        else
        {
            // The token is read each time, as the tokens that Kubernetes and others put in the file are
            // short-lived and replaced while the backup runs
            var response = await m_sts.AssumeRoleWithWebIdentityAsync(new AssumeRoleWithWebIdentityRequest
            {
                RoleArn = m_roleArn,
                RoleSessionName = m_sessionName,
                WebIdentityToken = await ReadWebIdentityTokenAsync(m_webIdentityTokenFile).ConfigureAwait(false)
            }).ConfigureAwait(false);
            credentials = response.Credentials;
        }

        // Without an expiration, the credentials are requested again after the shortest duration of a role session
        return new CredentialsRefreshState(
            new ImmutableCredentials(credentials.AccessKeyId, credentials.SecretAccessKey, credentials.SessionToken),
            credentials.Expiration?.ToUniversalTime() ?? DateTime.UtcNow.AddMinutes(15));
    }

    /// <summary>
    /// Reads the web identity token from its file
    /// </summary>
    /// <param name="path">The path of the file</param>
    /// <returns>The token</returns>
    private static async Task<string> ReadWebIdentityTokenAsync(string path)
    {
        string token;
        try
        {
            token = (await File.ReadAllTextAsync(path).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new UserInformationException(Strings.S3Backend.WebIdentityTokenFileReadError(path, ex.Message), "S3WebIdentityTokenFileRead", ex);
        }

        if (string.IsNullOrEmpty(token))
            throw new UserInformationException(Strings.S3Backend.WebIdentityTokenFileEmptyError(path), "S3WebIdentityTokenFileEmpty");

        return token;
    }

    /// <inheritdoc/>
    protected override void Dispose(bool disposing)
    {
        if (disposing)
            m_sts.Dispose();
        base.Dispose(disposing);
    }
}
