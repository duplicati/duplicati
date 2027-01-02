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
using System.Linq;
using System.Threading.Tasks;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Duplicati.Library.Main;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Security;
using MimeKit;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Backs up and restores the mailbox of a real IMAP server, Dovecot in a container, and compares each
/// restored message with the bytes that were stored on the server. The other IMAP tests use a fake
/// session, so they do not show what the source reads from a server. The tests need Docker with Linux
/// containers, and are skipped without it. In CI that is the unit test job on Linux, as the Windows runners
/// have no Linux containers and the macOS runners have no Docker.
/// </summary>
[Category("SourceContainer")]
public class ImapSourceContainerTests : BasicSetupHelper
{
    private const string DovecotImage = "dovecot/dovecot:2.4.5";

    /// <summary>The port for IMAP with STARTTLS in the image</summary>
    private const int ImapPort = 31143;

    /// <summary>The port for IMAP with TLS from the start in the image</summary>
    private const int ImapsPort = 31993;

    private const string Username = "backup@example.com";

    /// <summary>The image accepts any user with the password of its USER_PASSWORD variable</summary>
    private const string Password = "only-for-this-test";

    /// <summary>
    /// Whether Docker runs and uses Linux containers; on Windows it can be set to Windows containers
    /// </summary>
    private static async Task<bool> IsLinuxDockerAvailableAsync()
    {
        try
        {
            using var client = new DockerClientConfiguration().CreateClient();
            return string.Equals((await client.System.GetSystemInfoAsync()).OSType, "linux", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Signs in to the server as the test does to fill the mailbox
    /// </summary>
    private static async Task<ImapClient> ConnectAsync(IContainer dovecot)
    {
        var client = new ImapClient { ServerCertificateValidationCallback = (_, _, _, _) => true, CheckCertificateRevocation = false };
        await client.ConnectAsync(dovecot.Hostname, dovecot.GetMappedPublicPort(ImapsPort), SecureSocketOptions.SslOnConnect);
        await client.AuthenticateAsync(Username, Password);
        return client;
    }

    /// <summary>
    /// The bytes of a message as a server stores them, with CRLF line ends
    /// </summary>
    private static byte[] Message(string subject, string body, byte[]? attachment)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress("Sender", "sender@example.com"));
        message.To.Add(new MailboxAddress("Backup", Username));
        message.Subject = subject;
        message.Date = new DateTimeOffset(2026, 12, 30, 8, 0, 0, TimeSpan.Zero);
        message.MessageId = Guid.NewGuid().ToString("N") + "@example.com";

        var builder = new BodyBuilder { TextBody = body };
        if (attachment != null)
            builder.Attachments.Add("data.bin", attachment);
        message.Body = builder.ToMessageBody();

        var format = FormatOptions.Default.Clone();
        format.NewLineFormat = NewLineFormat.Dos;
        using var stream = new MemoryStream();
        message.WriteTo(format, stream);
        return stream.ToArray();
    }

    /// <summary>
    /// Creates a folder on the server
    /// </summary>
    private static async Task<IMailFolder> CreateFolderAsync(IMailFolder parent, string name, bool isMessageFolder)
        => await parent.CreateAsync(name, isMessageFolder) ?? throw new InvalidOperationException($"The server did not create the folder {name}");

    /// <summary>
    /// Stores a message in a folder, and returns the name its file gets in the backup
    /// </summary>
    private static async Task<string> AppendAsync(IMailFolder folder, byte[] message)
    {
        using var stream = new MemoryStream(message);
        var uid = await folder.AppendAsync(await MimeMessage.LoadAsync(stream), MessageFlags.Seen);
        Assert.That(uid, Is.Not.Null, "The server did not return the id of the message");
        return uid!.Value.Id + ".eml";
    }

    /// <summary>
    /// The files below a folder, by their path relative to it with forward slashes
    /// </summary>
    private static Dictionary<string, byte[]> ReadTree(string folder)
        => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .ToDictionary(x => Path.GetRelativePath(folder, x).Replace('\\', '/'), File.ReadAllBytes);

    /// <summary>
    /// Restores a version into an empty folder and returns its files
    /// </summary>
    private async Task<Dictionary<string, byte[]>> RestoreAsync(Dictionary<string, string> options, int version)
    {
        if (Directory.Exists(RESTOREFOLDER))
            Directory.Delete(RESTOREFOLDER, true);
        Directory.CreateDirectory(RESTOREFOLDER);

        var restoreOptions = new Dictionary<string, string>(options) { ["restore-path"] = RESTOREFOLDER, ["version"] = version.ToString() };
        using (var c = new Controller("file://" + TARGETFOLDER, restoreOptions, null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));

        return ReadTree(RESTOREFOLDER);
    }

    private static void AssertSameFiles(Dictionary<string, byte[]> restored, Dictionary<string, byte[]> expected)
    {
        Assert.That(restored.Keys.Order(StringComparer.Ordinal), Is.EqualTo(expected.Keys.Order(StringComparer.Ordinal)));
        foreach (var (path, content) in expected)
            Assert.That(restored[path], Is.EqualTo(content), $"The restored message {path} differs from the message on the server");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AMailboxOnDovecotIsBackedUpAndRestoredAsync(bool useSsl)
    {
        if (!await IsLinuxDockerAvailableAsync())
            Assert.Ignore("Docker with Linux containers is not available");

        var dovecot = new ContainerBuilder()
            .WithImage(DovecotImage)
            .WithEnvironment("USER_PASSWORD", Password)
            .WithPortBinding(ImapPort, true)
            .WithPortBinding(ImapsPort, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(ImapsPort))
            .Build();

        try
        {
            try
            {
                await dovecot.StartAsync();
            }
            catch (Exception ex) when (ex is DockerApiException || ex.InnerException is DockerApiException)
            {
                Assert.Ignore($"The container could not start: {ex.Message}");
            }

            // A name with a character that is not ASCII, and one with characters a file name cannot have
            const string umlautFolder = "Entwürfe";
            const string escapedFolder = "Q&A: 50%";
            var large = new byte[2 * 1024 * 1024];
            new Random(42).NextBytes(large);

            var expected = new Dictionary<string, byte[]>();
            string removedPath;
            using (var client = await ConnectAsync(dovecot))
            {
                var top = client.GetFolder(client.PersonalNamespaces[0]);
                var work = await CreateFolderAsync(top, "Work", false);
                var projects = await CreateFolderAsync(work, "Projects", true);
                var umlaut = await CreateFolderAsync(top, umlautFolder, true);
                var escaped = await CreateFolderAsync(top, escapedFolder, true);
                await CreateFolderAsync(top, "Empty", true);

                var plain = Message("A plain message", "Hello\r\nWorld\r\n", null);
                removedPath = "INBOX/" + await AppendAsync(client.Inbox, plain);
                expected[removedPath] = plain;

                var unicode = Message("Grüße aus 東京 ✉", "Zeile mit Umlauten: äöüß\r\n日本語の行\r\n", null);
                expected["INBOX/" + await AppendAsync(client.Inbox, unicode)] = unicode;

                var withAttachment = Message("With an attachment", "See the file\r\n", large);
                expected["Work/Projects/" + await AppendAsync(projects, withAttachment)] = withAttachment;

                var draft = Message("In a folder with an umlaut", "Text\r\n", null);
                expected[umlautFolder + "/" + await AppendAsync(umlaut, draft)] = draft;

                var question = Message("In a folder with an escaped name", "Text\r\n", null);
                expected["Q&A%3A 50%25/" + await AppendAsync(escaped, question)] = question;

                await client.DisconnectAsync(true);
            }

            var port = dovecot.GetMappedPublicPort(useSsl ? ImapsPort : ImapPort);
            var source = $"@/mail|imap://{dovecot.Hostname}:{port}/?auth-username={Uri.EscapeDataString(Username)}&auth-password={Password}&accept-any-ssl-certificate=true"
                + (useSsl ? "&use-ssl=true" : string.Empty);

            var options = TestOptions;
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var first = await c.BackupAsync([source]);
                TestUtils.AssertResults(first);
                Assert.That(first.AddedFiles, Is.EqualTo(expected.Count));
            }

            AssertSameFiles(await RestoreAsync(options, 0), expected);
            var firstVersion = new Dictionary<string, byte[]>(expected);

            // One message goes and one comes; the others are not read again
            using (var client = await ConnectAsync(dovecot))
            {
                await client.Inbox.OpenAsync(FolderAccess.ReadWrite);
                var removedUid = new UniqueId(uint.Parse(Path.GetFileNameWithoutExtension(removedPath)));
                await client.Inbox.AddFlagsAsync(removedUid, MessageFlags.Deleted, true);
                await client.Inbox.ExpungeAsync();
                expected.Remove(removedPath);

                var later = Message("A later message", "New\r\n", null);
                expected["INBOX/" + await AppendAsync(client.Inbox, later)] = later;
                await client.DisconnectAsync(true);
            }

            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            {
                var second = await c.BackupAsync([source]);
                TestUtils.AssertResults(second);
                Assert.That(second.AddedFiles, Is.EqualTo(1));
                Assert.That(second.DeletedFiles, Is.EqualTo(1));
                Assert.That(second.OpenedFiles, Is.EqualTo(1), "Only the new message is read from the server");
            }

            AssertSameFiles(await RestoreAsync(options, 0), expected);
            AssertSameFiles(await RestoreAsync(options, 1), firstVersion);
        }
        finally
        {
            await dovecot.DisposeAsync();
        }
    }
}
