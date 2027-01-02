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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider.Builtin.IMAP;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// A message is named by its unique id, which only names the same message while the UIDVALIDITY
/// of the folder stays the same. If the folder is recreated between the listing and the read,
/// the id may name another message, so the IMAP source must not read it (issue #8308).
/// These tests run MailKit against a scripted server that gives a folder a new UIDVALIDITY
/// when it is opened again.
/// </summary>
[TestFixture]
[Category("SourceProvider")]
[NonParallelizable]
public class ImapUidValidityTests : BasicSetupHelper
{
    /// <summary>
    /// An IMAP server with two folders of one message each. Each time a folder is opened,
    /// its UIDVALIDITY is taken from the list for that folder, so a test can change it.
    /// </summary>
    private sealed class ScriptedImapServer : IDisposable
    {
        private readonly TcpListener m_listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource m_stop = new();
        private readonly Task m_accept;

        /// <summary>The UIDVALIDITY to give each time a folder is opened; the last value is repeated</summary>
        public readonly Dictionary<string, uint[]> UidValidities = new() { ["INBOX"] = [7], ["Other"] = [9] };
        /// <summary>The number of times each folder was opened</summary>
        public readonly ConcurrentDictionary<string, int> Opened = new();
        /// <summary>The commands received, without their tags</summary>
        public readonly ConcurrentQueue<string> Commands = new();

        public static byte[] Message(string folder) => Encoding.ASCII.GetBytes($"Subject: {folder}\r\n\r\nbody of {folder}\r\n");

        public ScriptedImapServer()
        {
            m_listener.Start();
            m_accept = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)m_listener.LocalEndpoint).Port;

        private async Task AcceptAsync()
        {
            while (!m_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await m_listener.AcceptTcpClientAsync(m_stop.Token); }
                catch { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using var _ = client;
            var stream = client.GetStream();
            var reader = new StreamReader(stream, Encoding.ASCII);
            string? selected = null;

            async Task Send(string text) => await stream.WriteAsync(Encoding.ASCII.GetBytes(text));

            try
            {
                await Send("* OK [CAPABILITY IMAP4rev1] ready\r\n");
                while (await reader.ReadLineAsync() is { } line)
                {
                    var space = line.IndexOf(' ');
                    var tag = line[..space];
                    var command = line[(space + 1)..];
                    Commands.Enqueue(command);
                    var verb = command.Split(' ')[0].ToUpperInvariant();

                    switch (verb)
                    {
                        case "CAPABILITY":
                            await Send($"* CAPABILITY IMAP4rev1\r\n{tag} OK done\r\n");
                            break;
                        case "LOGIN":
                            await Send($"{tag} OK [CAPABILITY IMAP4rev1] logged in\r\n");
                            break;
                        case "LIST":
                            if (command.EndsWith("\"\"", StringComparison.Ordinal))
                                await Send($"* LIST (\\Noselect) \"/\" \"\"\r\n{tag} OK done\r\n");
                            else
                                await Send($"* LIST () \"/\" INBOX\r\n* LIST () \"/\" Other\r\n{tag} OK done\r\n");
                            break;
                        case "EXAMINE":
                        case "SELECT":
                            selected = command.Split(' ', 2)[1].Trim('"');
                            var count = Opened.AddOrUpdate(selected, 1, (_, n) => n + 1);
                            var validities = UidValidities[selected];
                            var validity = validities[Math.Min(count, validities.Length) - 1];
                            await Send($"* 1 EXISTS\r\n* 0 RECENT\r\n* FLAGS (\\Seen)\r\n* OK [UIDVALIDITY {validity}] ok\r\n* OK [UIDNEXT 2] ok\r\n{tag} OK [READ-ONLY] done\r\n");
                            break;
                        case "FETCH":
                            await Send($"* 1 FETCH (UID 1 RFC822.SIZE {Message(selected!).Length} INTERNALDATE \"01-Dec-2026 08:30:00 +0000\")\r\n{tag} OK done\r\n");
                            break;
                        case "UID":
                            var body = Message(selected!);
                            await Send($"* 1 FETCH (UID 1 BODY[] {{{body.Length}}}\r\n");
                            await stream.WriteAsync(body);
                            await Send($")\r\n{tag} OK done\r\n");
                            break;
                        case "LOGOUT":
                            await Send($"* BYE bye\r\n{tag} OK done\r\n");
                            return;
                        default:
                            await Send($"{tag} OK done\r\n");
                            break;
                    }
                }
            }
            catch (IOException)
            {
            }
        }

        public void Dispose()
        {
            m_stop.Cancel();
            m_listener.Stop();
            try { m_accept.Wait(TimeSpan.FromSeconds(5)); } catch { }
        }
    }

    private static ImapOptions Options(int port)
        => new("127.0.0.1", port, "user", "secret", new SslOptionsHelper.SslCertificateOptions(false, false, [], false), "");

    [Test]
    public async Task AMessageIsReadWhenTheFolderIsUnchangedAsync()
    {
        using var server = new ScriptedImapServer();
        using var session = new MailKitImapSession(Options(server.Port));

        var inbox = await session.ListMessagesAsync("INBOX", CancellationToken.None);
        await session.ListMessagesAsync("Other", CancellationToken.None);
        Assert.That((inbox.UidValidity, inbox.Messages.Single().Uid), Is.EqualTo((7u, 1u)));

        // Reading from INBOX opens it again, with the same UIDVALIDITY
        using var stream = await session.OpenMessageAsync("INBOX", inbox.UidValidity, 1, CancellationToken.None);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy);

        Assert.That(copy.ToArray(), Is.EqualTo(ScriptedImapServer.Message("INBOX")));
        Assert.That(server.Opened["INBOX"], Is.EqualTo(2));
        // The body is read without setting the \Seen flag
        Assert.That(server.Commands.Where(x => x.StartsWith("UID FETCH", StringComparison.OrdinalIgnoreCase)), Has.All.Contains("BODY.PEEK[]"));
        Assert.That(server.Commands.Where(x => x.StartsWith("EXAMINE", StringComparison.OrdinalIgnoreCase)).Count(), Is.EqualTo(3));
        Assert.That(server.Commands, Has.None.StartsWith("SELECT"));
    }

    [Test]
    public async Task AMessageIsNotReadWhenTheFolderWasRecreatedAsync()
    {
        using var server = new ScriptedImapServer();
        server.UidValidities["INBOX"] = [7, 8];
        using var session = new MailKitImapSession(Options(server.Port));

        var inbox = await session.ListMessagesAsync("INBOX", CancellationToken.None);
        await session.ListMessagesAsync("Other", CancellationToken.None);

        Assert.ThrowsAsync<ImapUidValidityChangedException>(() => session.OpenMessageAsync("INBOX", inbox.UidValidity, 1, CancellationToken.None));
        Assert.That(server.Commands, Has.None.StartsWith("UID FETCH"), "The message must not be fetched");
    }

    [Test]
    public async Task ABackupLeavesOutTheMessagesOfARecreatedFolderAsync()
    {
        using var server = new ScriptedImapServer();
        // INBOX is opened when it is listed, and again when its message is read
        server.UidValidities["INBOX"] = [7, 8];

        var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await c.BackupAsync([$"@/mail|imap://127.0.0.1:{server.Port}/?auth-username=user&auth-password=secret"]);

        TestContext.Out.WriteLine($"Result: {result.ParsedResult}, added {result.AddedFiles}, warnings: {string.Join(" | ", result.Warnings)}, errors: {string.Join(" | ", result.Errors)}");
        Assert.That(result.AddedFiles, Is.EqualTo(1), "Only the message of the unchanged folder is backed up");
        Assert.That(result.Warnings.Concat(result.Errors), Has.Some.Contains("recreated or renumbered"));
        Assert.That(server.Commands.Count(x => x.StartsWith("UID FETCH", StringComparison.OrdinalIgnoreCase)), Is.EqualTo(1), "Only the message of the unchanged folder is fetched");
    }
}
