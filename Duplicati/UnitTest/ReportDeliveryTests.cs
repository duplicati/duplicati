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
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Library.Modules.Builtin;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the reports arrive as they were written
/// </summary>
[TestFixture]
[Category("ReportHelper")]
public class ReportDeliveryTests
{
    private sealed record Mail(List<string> Recipients, List<string> Lines);

    private static void RunModule(ReportHelper module, Dictionary<string, string?> options, string error)
    {
        module.Configure(options);
        var url = "file://target";
        string[]? paths = [];
        module.OnStart("Backup", ref url, ref paths);
        module.OnFinish(null, new Exception(error));
    }

    private static async Task<Mail> ReceiveMailAsync(string recipients, string error)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var mail = new Mail([], []);
        var server = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };
            await writer.WriteLineAsync("220 test ESMTP");
            while (await reader.ReadLineAsync() is string line)
            {
                if (line.StartsWith("RCPT TO:", StringComparison.OrdinalIgnoreCase))
                    mail.Recipients.Add(line["RCPT TO:".Length..].Split('>')[0].Trim(' ', '<'));
                if (line == "DATA")
                {
                    await writer.WriteLineAsync("354 go");
                    while (await reader.ReadLineAsync() is string data && data != ".")
                        mail.Lines.Add(data);
                }

                await writer.WriteLineAsync(line == "QUIT" ? "221 bye" : line.StartsWith("EHLO", StringComparison.Ordinal) ? "250-test\r\n250 8BITMIME" : "250 ok");
                if (line == "QUIT")
                    break;
            }
        });

        RunModule(new SendMail(), new Dictionary<string, string?>
        {
            ["send-mail-to"] = recipients,
            ["send-mail-from"] = "duplicati",
            ["send-mail-url"] = $"smtp://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}"
        }, error);
        await server.WaitAsync(TimeSpan.FromSeconds(30));
        return mail;
    }

    [TestCase("\"Sample, Peter\" <peter@example.com>, John Sample <john@example.com>,admin@example.com", "peter@example.com|john@example.com|admin@example.com")]
    [TestCase("\"Peter Sample\" <peter@example.com>", "peter@example.com")]
    [TestCase("\"Peter Sample <peter@example.com>\",\"john@example.com\"", "peter@example.com|john@example.com")]
    [TestCase("root", "root")]
    public async Task MailIsSentToEveryRecipient(string recipients, string expected)
    {
        var mail = await ReceiveMailAsync(recipients, "failed");
        Assert.That(string.Join("|", mail.Recipients), Is.EqualTo(expected));
        if (expected.Contains('@'))
            Assert.That(mail.Lines, Has.Some.Match("^From: .*<duplicati@example.com>$"));
    }

    [Test]
    public async Task MailLogHasNoEmptyCharacters()
    {
        var messages = new List<string>();
        var completed = false;
        using (Log.StartScope(x =>
        {
            if (x.Id == "SendMailResult")
                messages.Add(x.FormattedMessage);
            completed |= x.Id == "SendMailComplete";
        }, _ => true))
            await ReceiveMailAsync("admin@example.com", "failed");

        Assert.That(completed, Is.True);
        Assert.That(messages, Has.Count.EqualTo(1));
        Assert.That(messages[0].Count(x => x == '\0'), Is.Zero);
    }

    /// <summary>
    /// The message is encoded in parts, and a character that needs two positions can be at the end of a part
    /// </summary>
    [Test]
    public async Task HttpReportKeepsAllCharacters([Values(0, 1)] int offset)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var url = $"http://127.0.0.1:{((IPEndPoint)probe.LocalEndpoint).Port}/";
        probe.Stop();

        using var listener = new HttpListener();
        listener.Prefixes.Add(url);
        listener.Start();
        var server = Task.Run(async () =>
        {
            var context = await listener.GetContextAsync();
            using var reader = new StreamReader(context.Request.InputStream);
            var body = await reader.ReadToEndAsync();
            context.Response.Close();
            return body;
        });

        var text = new string('x', offset) + string.Concat(Enumerable.Repeat("\U0001F600", 3000));
        RunModule(new SendHttpMessage(), new Dictionary<string, string?> { ["send-http-url"] = url, ["send-http-message"] = text }, "failed");
        var received = await server.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.That(Uri.UnescapeDataString(received["message=".Length..]) == text, Is.True);
    }

    [Test]
    public void XmppRecipientsCanHaveSpaces()
    {
        var recipients = new List<string>();
        SendJabberMessage.SendToRecipients("first@example.com, second@example.com ", x => recipients.Add(x.ToString()));
        Assert.That(recipients, Is.EqualTo(new[] { "first@example.com", "second@example.com" }));
    }
}
