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

using Duplicati.Library.Utility;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;

namespace Duplicati.Library.SourceProvider.Builtin.IMAP;

/// <summary>
/// An <see cref="IImapSession"/> that talks to the server with MailKit. One connection is kept for
/// the session, and the calls take turns on it, as an IMAP connection runs one command at a time.
/// Folders are opened read-only, so reading a message does not mark it as read.
/// </summary>
public sealed class MailKitImapSession : IImapSession
{
    private readonly ImapOptions m_options;
    private readonly SemaphoreSlim m_lock = new(1, 1);
    private ImapClient? m_client;
    private IMailFolder? m_openFolder;

    /// <summary>
    /// Creates a session; it connects on the first call
    /// </summary>
    /// <param name="options">The connection options</param>
    public MailKitImapSession(ImapOptions options)
    {
        m_options = options;
    }

    /// <summary>
    /// Connects and signs in, unless the connection is still open
    /// </summary>
    private async Task<ImapClient> GetClientAsync(CancellationToken cancellationToken)
    {
        if (m_client is { IsConnected: true, IsAuthenticated: true })
            return m_client;

        m_client?.Dispose();
        m_client = null;
        m_openFolder = null;

        var client = new ImapClient();
        try
        {
            // Without any of the certificate options, MailKit validates the certificate as usual
            if (m_options.Ssl.AcceptAllCertificates || m_options.Ssl.AcceptSpecificCertificateHashes.Length > 0 || m_options.Ssl.IgnoreRevocationFailure)
            {
                client.ServerCertificateValidationCallback = new SslCertificateValidator(m_options.Ssl.AcceptAllCertificates, m_options.Ssl.AcceptSpecificCertificateHashes, m_options.Ssl.IgnoreRevocationFailure).ValidateServerCertificate;
                client.CheckCertificateRevocation = false;
            }

            await client.ConnectAsync(m_options.Host, m_options.Port, m_options.Ssl.UseSSL ? SecureSocketOptions.SslOnConnect : SecureSocketOptions.StartTlsWhenAvailable, cancellationToken).ConfigureAwait(false);
            await client.AuthenticateAsync(m_options.Username, m_options.Password, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            client.Dispose();
            throw;
        }

        return m_client = client;
    }

    /// <summary>
    /// Opens a folder read-only, unless it is the folder already open
    /// </summary>
    private async Task<IMailFolder> OpenFolderAsync(string folder, CancellationToken cancellationToken)
    {
        var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
        if (m_openFolder != null && m_openFolder.IsOpen && string.Equals(m_openFolder.FullName, folder, StringComparison.Ordinal))
            return m_openFolder;

        var mailFolder = await client.GetFolderAsync(folder, cancellationToken).ConfigureAwait(false);
        await mailFolder.OpenAsync(FolderAccess.ReadOnly, cancellationToken).ConfigureAwait(false);
        return m_openFolder = mailFolder;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ImapFolderInfo>> ListFoldersAsync(CancellationToken cancellationToken)
    {
        await m_lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var client = await GetClientAsync(cancellationToken).ConfigureAwait(false);
            var folders = new List<IMailFolder>();
            foreach (var ns in client.PersonalNamespaces)
                folders.AddRange(await client.GetFoldersAsync(ns, false, cancellationToken).ConfigureAwait(false));

            // INBOX is always there, but some servers leave it out of the namespace listing
            if (!folders.Any(x => string.Equals(x.FullName, client.Inbox.FullName, StringComparison.OrdinalIgnoreCase)))
                folders.Add(client.Inbox);

            return folders
                .Where(x => !x.Attributes.HasFlag(FolderAttributes.NonExistent))
                .Select(x => new ImapFolderInfo(x.FullName, x.DirectorySeparator, !x.Attributes.HasFlag(FolderAttributes.NoSelect)))
                .ToList();
        }
        finally
        {
            m_lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ImapFolderContents> ListMessagesAsync(string folder, CancellationToken cancellationToken)
    {
        await m_lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mailFolder = await OpenFolderAsync(folder, cancellationToken).ConfigureAwait(false);
            if (mailFolder.Count == 0)
                return new ImapFolderContents(mailFolder.UidValidity, []);

            var summaries = await mailFolder.FetchAsync(0, -1, new FetchRequest(MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.InternalDate), cancellationToken).ConfigureAwait(false);
            return new ImapFolderContents(
                mailFolder.UidValidity,
                summaries.Select(x => new ImapMessageInfo(x.UniqueId.Id, x.Size.HasValue ? (long)x.Size.Value : -1, x.InternalDate)).ToList());
        }
        finally
        {
            m_lock.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Stream> OpenMessageAsync(string folder, uint uidValidity, uint uid, CancellationToken cancellationToken)
    {
        await m_lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var mailFolder = await OpenFolderAsync(folder, cancellationToken).ConfigureAwait(false);
            if (mailFolder.UidValidity != uidValidity)
                throw new ImapUidValidityChangedException(folder);

            // The empty section is the whole message as the server stores it (BODY.PEEK[]),
            // which is read to the end before the call returns
            return await mailFolder.GetStreamAsync(new UniqueId(uid), string.Empty, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            m_lock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        try
        {
            if (m_client?.IsConnected == true)
                m_client.Disconnect(true);
        }
        catch
        {
            // The connection is closed anyway when the client is disposed
        }

        m_client?.Dispose();
        m_client = null;
        m_lock.Dispose();
    }
}
