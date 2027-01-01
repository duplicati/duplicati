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

using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using NUnit.Framework;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores messages to the mailbox of a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GmailRestoreTests
{
    /// <summary>
    /// A message in the simulated mailbox
    /// </summary>
    /// <param name="Id">The id</param>
    /// <param name="Header">The Message-Id header with its name, or an empty text if there is none</param>
    /// <param name="Labels">The names of the labels</param>
    private sealed record SimMessage(string Id, string Header, HashSet<string> Labels);

    /// <summary>
    /// A mailbox with labels that have their name as the id, which lists its messages in small pages
    /// </summary>
    private sealed class FakeMailbox : GoogleRestoreFake
    {
        private const int PAGE_SIZE = 2;
        private const string MAILBOX = $"/gmail/v1/users/{USER}";

        /// <summary>
        /// The messages in the mailbox
        /// </summary>
        public readonly List<SimMessage> Messages = [];

        /// <summary>
        /// The number of times a label was added to a message
        /// </summary>
        public int Modifications;

        /// <summary>
        /// The number of times a message was imported with labels that Gmail accepts
        /// </summary>
        public int Imports;

        /// <summary>
        /// Whether an import of a message that is in the mailbox is answered with that message
        /// </summary>
        public bool DeduplicatesImports;

        /// <summary>
        /// The labels that Gmail manages
        /// </summary>
        private static readonly string[] SYSTEM_LABELS = ["INBOX", "SENT", "DRAFT", "TRASH", "SPAM", "UNREAD", "STARRED", "IMPORTANT", "CHAT"];

        private readonly List<string> _labels = ["Restored"];

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            var messagePath = Regex.Match(request.Path, $"^{Regex.Escape(MAILBOX)}/messages/([^/]+)(/modify)?$");
            switch (request.Method, request.Path)
            {
                case ("GET", $"{MAILBOX}/labels"):
                    return Json(new
                    {
                        labels = SYSTEM_LABELS.Select(x => new { id = x, name = x, type = "system" })
                            .Concat(_labels.Select(x => new { id = x, name = x, type = "user" }))
                    });

                case ("POST", $"{MAILBOX}/labels"):
                    var label = request.Json.GetProperty("name").GetString()!;
                    _labels.Add(label);
                    return Json(new { id = label, name = label });

                case ("PUT", _) when request.Path.StartsWith($"{MAILBOX}/labels/", System.StringComparison.Ordinal):
                    return Json(new { id = request.Path.Split('/').Last() });

                case ("GET", $"{MAILBOX}/messages"):
                    var query = request.Query.GetValueOrDefault("q");
                    var includeHidden = string.Equals(request.Query.GetValueOrDefault("includeSpamTrash"), "true", System.StringComparison.OrdinalIgnoreCase);
                    var found = Messages.Where(x => (query == null || (x.Header != "" && "rfc822msgid:" + HeaderValue(x) == query))
                        && (includeHidden || !x.Labels.Overlaps(["TRASH", "SPAM"])));
                    return Json(new { messages = found.Take(PAGE_SIZE).Select(x => new { id = x.Id }) });

                case ("POST", $"{MAILBOX}/messages/import"):
                    var raw = Encoding.UTF8.GetString(System.Convert.FromBase64String(
                        request.Json.GetProperty("raw").GetString()!.Replace('-', '+').Replace('_', '/') + "=="[..((4 - request.Json.GetProperty("raw").GetString()!.Length % 4) % 4)]));
                    var created = new SimMessage($"new{Messages.Count}", raw.Split("\r\n")[0],
                        request.Json.GetProperty("labelIds").EnumerateArray().Select(x => x.GetString()!).ToHashSet());
                    if (created.Labels.Contains("CHAT"))
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "invalidArgument", "Invalid label");
                    Imports++;
                    if (DeduplicatesImports && created.Header != "" && Messages.FirstOrDefault(x => x.Header == created.Header) is { } duplicate)
                        return Json(new { id = duplicate.Id, labelIds = duplicate.Labels });
                    Messages.Add(created);
                    return Json(new { id = created.Id, labelIds = created.Labels });

                case ("GET", _) when messagePath.Success:
                    var message = Messages.Single(x => x.Id == messagePath.Groups[1].Value);
                    var headers = message.Header == "" ? [] : new[] { new { name = message.Header.Split(": ")[0], value = HeaderValue(message) } };
                    return Json(new { id = message.Id, labelIds = message.Labels, payload = new { headers } });

                case ("POST", _) when messagePath.Groups[2].Success:
                    var added = LabelIds(request, "addLabelIds");
                    if (added.Contains("SENT") || added.Contains("DRAFT") || added.Contains("CHAT"))
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "invalidArgument", "Invalid label");
                    if (added.Count > 0)
                        Modifications++;
                    Messages.Single(x => x.Id == messagePath.Groups[1].Value).Labels.UnionWith(added);
                    Messages.Single(x => x.Id == messagePath.Groups[1].Value).Labels.ExceptWith(LabelIds(request, "removeLabelIds"));
                    return Json(new { id = messagePath.Groups[1].Value });

                default:
                    return null;
            }
        }

        private static string HeaderValue(SimMessage message) => message.Header.Split(": ")[1];

        private static List<string> LabelIds(GoogleRestoreRequest request, string name)
            => request.Json.TryGetProperty(name, out var ids) && ids.ValueKind == System.Text.Json.JsonValueKind.Array
                ? ids.EnumerateArray().Select(x => x.GetString()!).ToList()
                : [];
    }

    /// <summary>
    /// Restores messages and checks that the restore has no problems
    /// </summary>
    private static async Task RestoreAsync(FakeMailbox mailbox, bool ignoreExisting, params SimMessage[] messages)
        => Assert.That(await RestoreWithWarningsAsync(mailbox, ignoreExisting, messages), Is.Empty);

    /// <summary>
    /// Restores messages and returns the warnings and errors of the restore
    /// </summary>
    private static async Task<List<string>> RestoreWithWarningsAsync(FakeMailbox mailbox, bool ignoreExisting, params SimMessage[] messages)
    {
        var items = messages.SelectMany(x => x.Labels).Distinct()
            .Select(x => new GoogleRestoreTestSupport.Item($"Gmail/{x}/", "GmailLabel", null, new Dictionary<string, string?> { ["gsuite:Name"] = x }))
            .ToList();
        foreach (var message in messages)
            foreach (var label in message.Labels)
            {
                var metadata = new Dictionary<string, string?> { ["gsuite:Id"] = message.Id };
                if (message.Header != "")
                    metadata["gsuite:Message-Id"] = message.Header.Split(": ")[1];
                items.Add(new($"Gmail/{label}/{message.Id}.eml", "GmailMessage", Encoding.UTF8.GetBytes($"{message.Header}\r\nSubject: {message.Id}\r\n\r\nbody"), metadata));
            }

        var log = await GoogleRestoreTestSupport.RestoreAsync(mailbox, ignoreExisting, items);
        Assert.That(mailbox.UnexpectedRequests, Is.Empty);
        return log.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage).ToList();
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase("Message-ID: <one@example.com>", false)]
    [TestCase("Message-Id: <one@example.com>", false)]
    [TestCase("", false)]
    [TestCase("Message-ID: <one@example.com>", true)]
    public async Task MessageWithSeveralLabelsIsRestoredOnce(string header, bool ignoreExisting)
    {
        var mailbox = new FakeMailbox();
        await RestoreAsync(mailbox, ignoreExisting, new SimMessage("one", header, ["Work", "Project", "Later"]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(mailbox.Messages[0].Labels, Is.EquivalentTo(new[] { "Work", "Project", "Later" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ExistingMessageOnlyGetsTheMissingLabels()
    {
        // The existing message is not on the first page of the listing
        var mailbox = new FakeMailbox();
        for (var i = 0; i < 3; i++)
            mailbox.Messages.Add(new($"other{i}", $"Message-ID: <other{i}@example.com>", []));
        var existing = new SimMessage("existing", "Message-ID: <one@example.com>", ["Work"]);
        mailbox.Messages.Add(existing);

        await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", ["Work", "Project"]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(4));
        Assert.That(existing.Labels, Is.EquivalentTo(new[] { "Work", "Project" }));
        Assert.That(mailbox.Modifications, Is.EqualTo(1));
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase("Work,SENT", "Work,SENT")]
    [TestCase("SENT,Work", "Work,SENT")]
    [TestCase("DRAFT,Work", "Work,DRAFT")]
    [TestCase("TRASH,Work", "Work")]
    [TestCase("Work,SPAM", "Work")]
    [TestCase("TRASH", "TRASH")]
    public async Task MessageGetsTheSystemLabelsThatDoNotHideIt(string labels, string expected)
    {
        var mailbox = new FakeMailbox();
        await RestoreAsync(mailbox, true, new SimMessage("one", "Message-ID: <one@example.com>", [.. labels.Split(',')]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(mailbox.Messages[0].Labels, Is.EquivalentTo(expected.Split(',')));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ExistingMessageIsNotHiddenOrGivenLabelsGmailRefuses()
    {
        var mailbox = new FakeMailbox();
        var existing = new SimMessage("existing", "Message-ID: <one@example.com>", []);
        mailbox.Messages.Add(existing);

        await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", ["Work", "SENT", "TRASH"]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(existing.Labels, Is.EquivalentTo(new[] { "Work" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task HiddenMessageIsRestoredOnce([Values("TRASH", "SPAM")] string label)
    {
        var mailbox = new FakeMailbox();
        for (var i = 0; i < 2; i++)
            await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", [label]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(mailbox.Messages[0].Labels, Is.EquivalentTo(new[] { label }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task MessageIsRestoredToItsLabelWhenACopyIsInTheTrash()
    {
        var mailbox = new FakeMailbox();
        mailbox.Messages.Add(new("deleted", "Message-ID: <one@example.com>", ["TRASH"]));

        await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", ["Work"]));

        Assert.That(mailbox.Messages.Select(x => string.Join(",", x.Labels)), Is.EquivalentTo(new[] { "TRASH", "Work" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task DifferentMessagesAreAllRestored()
    {
        SimMessage[] messages =
        [
            new("one", "Message-ID: <one@example.com>", ["Work"]),
            new("two", "Message-ID: <two@example.com>", ["Work"]),
            new("three", "", ["Work"]),
            new("four", "", ["Work"])
        ];

        var mailbox = new FakeMailbox();
        await RestoreAsync(mailbox, false, messages);
        Assert.That(mailbox.Messages, Has.Count.EqualTo(4));
        Assert.That(mailbox.Modifications, Is.Zero);
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase("Work,CHAT", "Work")]
    [TestCase("CHAT,Work,SENT", "Work,SENT")]
    public async Task MessageIsRestoredWithoutTheLabelsGmailRefuses(string labels, string expected)
    {
        var mailbox = new FakeMailbox();
        var warnings = await RestoreWithWarningsAsync(mailbox, true, new SimMessage("one", "Message-ID: <one@example.com>", [.. labels.Split(',')]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(mailbox.Messages[0].Labels, Is.EquivalentTo(expected.Split(',')));
        Assert.That(warnings, Has.Count.EqualTo(1));
        Assert.That(warnings[0], Does.Contain("CHAT"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task MessageThatGmailRefusesWithEveryLabelIsReported()
    {
        var mailbox = new FakeMailbox();
        var warnings = await RestoreWithWarningsAsync(mailbox, true, new SimMessage("one", "Message-ID: <one@example.com>", ["CHAT"]));

        Assert.That(mailbox.Messages, Is.Empty);
        Assert.That(warnings, Is.Not.Empty);
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task ExistingMessageKeepsItsState()
    {
        // The message was read and archived after the backup
        var mailbox = new FakeMailbox();
        var existing = new SimMessage("existing", "Message-ID: <one@example.com>", ["STARRED"]);
        mailbox.Messages.Add(existing);

        await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", ["Work", "INBOX", "UNREAD", "IMPORTANT"]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(existing.Labels, Is.EquivalentTo(new[] { "STARRED", "Work" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task MessageIsTakenOutOfTheTrashWhenTheImportIsAnsweredWithThatCopy()
    {
        var mailbox = new FakeMailbox { DeduplicatesImports = true };
        mailbox.Messages.Add(new("deleted", "Message-ID: <one@example.com>", ["TRASH", "Old"]));

        await RestoreAsync(mailbox, false, new SimMessage("one", "Message-ID: <one@example.com>", ["Work", "Project"]));

        Assert.That(mailbox.Messages, Has.Count.EqualTo(1));
        Assert.That(mailbox.Messages[0].Labels, Is.EquivalentTo(new[] { "Old", "Work", "Project" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task DifferentMessagesWithTheSameMessageIdAreAllRestored()
    {
        var mailbox = new FakeMailbox();
        await RestoreAsync(mailbox, false,
            new SimMessage("one", "Message-ID: <one@example.com>", ["Work"]),
            new SimMessage("two", "Message-ID: <one@example.com>", ["Work", "Project"]));

        Assert.That(mailbox.Messages.Select(x => string.Join(",", x.Labels.Order())), Is.EquivalentTo(new[] { "Work", "Project,Work" }));
        Assert.That(mailbox.Modifications, Is.Zero);

        // A second restore finds both in the mailbox
        await RestoreAsync(mailbox, false,
            new SimMessage("one", "Message-ID: <one@example.com>", ["Work"]),
            new SimMessage("two", "Message-ID: <one@example.com>", ["Work", "Project"]));
        Assert.That(mailbox.Messages, Has.Count.EqualTo(2));
    }
}
