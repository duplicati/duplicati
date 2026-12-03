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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Proprietary.Office365;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Restores backed up mail into an Outlook data file
/// </summary>
public class Office365PstRestoreProviderTests
{
    /// <summary>
    /// The signature the header of an Outlook data file starts with
    /// </summary>
    private static readonly byte[] PST_MAGIC = "!BDN"u8.ToArray();

    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        _folder = Path.Combine(Path.GetTempPath(), "pst-restore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_folder);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, true);
    }

    /// <summary>
    /// Creates a provider writing to the given data file
    /// </summary>
    /// <param name="pstPath">The data file path</param>
    /// <param name="overwrite">Whether an existing file may be replaced</param>
    /// <returns>The provider</returns>
    private static PstRestoreProvider CreateProvider(string pstPath, bool overwrite)
        => new PstRestoreProvider("office365-pst://" + pstPath, new Dictionary<string, string?> { { "overwrite", overwrite ? "true" : "false" } });

    /// <summary>
    /// Records the metadata of a restored folder-like entry
    /// </summary>
    private static Task WriteEntryAsync(PstRestoreProvider provider, string path, string type, string name)
        => provider.WriteMetadata(path + Path.DirectorySeparatorChar, new Dictionary<string, string?> { { "o365:Type", type }, { "o365:Name", name } }, false, false, true, CancellationToken.None);

    /// <summary>
    /// Restores a message, as its content and metadata files
    /// </summary>
    private static async Task WriteMessageAsync(PstRestoreProvider provider, string path, string subject, string eml, string? metadataJson)
    {
        await WriteEntryAsync(provider, path, "UserMailboxEmail", subject);
        await WriteFileAsync(provider, Path.Combine(path, "content.eml"), eml);
        if (metadataJson != null)
            await WriteFileAsync(provider, Path.Combine(path, "metadata.json"), metadataJson);
    }

    /// <summary>
    /// Restores a file
    /// </summary>
    private static async Task WriteFileAsync(PstRestoreProvider provider, string path, string content)
    {
        await using var stream = await provider.OpenWrite(path, CancellationToken.None);
        await stream.WriteAsync(Encoding.UTF8.GetBytes(content));
    }

    /// <summary>
    /// Builds a message with an HTML body, a hidden recipient and an attachment
    /// </summary>
    private static string BuildEml(string subject)
        => string.Join("\r\n",
            "From: Alice Example <alice@example.com>",
            "To: Bob Example <bob@example.com>",
            "Bcc: Carol Example <carol@example.com>",
            $"Subject: {subject}",
            "Date: Tue, 02 Jan 2024 03:04:05 +0000",
            "Message-ID: <msg-1@example.com>",
            "MIME-Version: 1.0",
            "Content-Type: multipart/mixed; boundary=\"b1\"",
            "",
            "--b1",
            "Content-Type: text/html; charset=utf-8",
            "",
            "<html><body><p>Hello æøå</p></body></html>",
            "--b1",
            "Content-Type: text/plain; name=\"note.txt\"",
            "Content-Disposition: attachment; filename=\"note.txt\"",
            "",
            "attachment text",
            "--b1--",
            "");

    [Test]
    [Category("Office365")]
    public async Task WritesDataFileForRestoredMail()
    {
        var pstPath = Path.Combine(_folder, "mailbox.pst");
        using var provider = CreateProvider(pstPath, false);
        Assert.That(provider.TargetDestination, Is.EqualTo(pstPath));
        await provider.Initialize(CancellationToken.None);

        var inbox = Path.Combine(pstPath, "inbox-id");
        var projects = Path.Combine(inbox, "projects-id");
        var empty = Path.Combine(pstPath, "empty-id");
        await WriteEntryAsync(provider, inbox, "UserMailboxFolder", "Inbox");
        await WriteEntryAsync(provider, projects, "UserMailboxFolder", "Projects/2026");
        await WriteEntryAsync(provider, empty, "UserMailboxFolder", "Empty");

        await WriteMessageAsync(provider, Path.Combine(inbox, "msg-1"), "First", BuildEml("First"),
            "{\"isRead\":false,\"receivedDateTime\":\"2024-01-02T03:04:06Z\",\"sentDateTime\":\"2024-01-02T03:04:05Z\",\"internetMessageId\":\"<msg-1@example.com>\"}");
        await WriteMessageAsync(provider, Path.Combine(projects, "msg-2"), "Second", BuildEml("Second"), null);
        await WriteMessageAsync(provider, Path.Combine(pstPath, "msg-3"), "In the root", BuildEml("In the root"), null);

        // An item that is not mail is skipped
        await WriteFileAsync(provider, Path.Combine(pstPath, "settings.json"), "{}");

        var progress = new List<double>();
        await provider.Finalize(progress.Add, true, CancellationToken.None);

        Assert.That(File.Exists(pstPath), Is.True);
        var header = new byte[PST_MAGIC.Length];
        using (var fs = File.OpenRead(pstPath))
        {
            Assert.That(fs.Read(header, 0, header.Length), Is.EqualTo(header.Length));
            Assert.That(fs.Length, Is.GreaterThan(1024));
        }

        Assert.That(header, Is.EqualTo(PST_MAGIC));
        Assert.That(progress, Has.Count.EqualTo(3));
        Assert.That(progress[^1], Is.EqualTo(1.0));
    }

    /// <summary>
    /// Records the metadata of a restored file
    /// </summary>
    private static Task WriteFileEntryAsync(PstRestoreProvider provider, string path, string type, string name, string? extraKey, string? extraValue)
    {
        var metadata = new Dictionary<string, string?> { { "o365:Type", type }, { "o365:Name", name } };
        if (extraKey != null)
            metadata[extraKey] = extraValue;
        return provider.WriteMetadata(path, metadata, false, false, false, CancellationToken.None);
    }

    [Test]
    [Category("Office365")]
    public async Task WritesCalendarContactsAndTasks()
    {
        var pstPath = Path.Combine(_folder, "items.pst");
        using var provider = CreateProvider(pstPath, false);
        await provider.Initialize(CancellationToken.None);

        // A calendar with a series, a changed occurrence of it and an attachment
        var calendar = Path.Combine(pstPath, "calendar", "group", "cal");
        await provider.WriteMetadata(calendar + Path.DirectorySeparatorChar, new Dictionary<string, string?> { { "o365:Type", "Calendar" }, { "o365:Name", "Kalender" }, { "o365:IsDefaultCalendar", "True" } }, false, false, true, CancellationToken.None);
        const string time = "{\"dateTime\":\"2026-03-02T08:00:00.0000000\",\"timeZone\":\"UTC\"}";
        await WriteEntryAsync(provider, Path.Combine(calendar, "series"), "CalendarEvent", "Series");
        await WriteFileAsync(provider, Path.Combine(calendar, "series", "content.json"),
            "{\"id\":\"series\",\"type\":\"seriesMaster\",\"subject\":\"Series\",\"start\":" + time + ",\"end\":" + time + "," +
            "\"recurrence\":{\"pattern\":{\"type\":\"weekly\",\"interval\":1,\"daysOfWeek\":[\"monday\"]},\"range\":{\"type\":\"numbered\",\"numberOfOccurrences\":4,\"recurrenceTimeZone\":\"Romance Standard Time\"}}}");
        await WriteFileAsync(provider, Path.Combine(calendar, "series", "attachment-1"), "attachment");
        await WriteFileEntryAsync(provider, Path.Combine(calendar, "series", "attachment-1"), "CalendarEventAttachment", "notes.txt", "o365:ContentType", "text/plain");
        await WriteEntryAsync(provider, Path.Combine(calendar, "changed"), "CalendarEvent", "Changed");
        await WriteFileAsync(provider, Path.Combine(calendar, "changed", "content.json"),
            "{\"id\":\"changed\",\"type\":\"exception\",\"seriesMasterId\":\"series\",\"subject\":\"Changed\",\"start\":" + time.Replace("03-02T08", "03-10T09") + ",\"end\":" + time.Replace("03-02T08", "03-10T10") + "}");

        // A contact with a photo, a contact in a folder and a contact group
        var contacts = Path.Combine(pstPath, "contacts");
        await WriteFileAsync(provider, Path.Combine(contacts, "c1.json"), "{\"displayName\":\"Jane Doe\",\"emailAddresses\":[{\"address\":\"jane@example.com\"}]}");
        await WriteFileEntryAsync(provider, Path.Combine(contacts, "c1.json"), "UserContact", "Jane Doe", null, null);
        await WriteFileAsync(provider, Path.Combine(contacts, "c1.photo"), "not really a picture");
        await WriteEntryAsync(provider, Path.Combine(contacts, "folder"), "UserContactFolder", "Suppliers");
        await WriteFileAsync(provider, Path.Combine(contacts, "folder", "c2.json"), "{\"displayName\":\"Supplier\"}");
        await WriteFileEntryAsync(provider, Path.Combine(contacts, "folder", "c2.json"), "UserContact", "Supplier", null, null);
        await WriteFileAsync(provider, Path.Combine(contacts, "g1.json"), "{\"displayName\":\"Team\"}");
        await WriteFileEntryAsync(provider, Path.Combine(contacts, "g1.json"), "UserContactGroup", "Team", null, null);
        await WriteFileAsync(provider, Path.Combine(contacts, "g1.members.json"), "[{\"emailAddress\":{\"name\":\"Rita\",\"address\":\"rita@example.com\"}}]");

        // A task in the default task list, and a task that cannot be read
        var list = Path.Combine(pstPath, "tasks", "list");
        await provider.WriteMetadata(list + Path.DirectorySeparatorChar, new Dictionary<string, string?> { { "o365:Type", "TaskList" }, { "o365:Name", "Tasks" }, { "o365:WellknownListName", "defaultList" } }, false, false, true, CancellationToken.None);
        await WriteFileAsync(provider, Path.Combine(list, "t1", "content.json"), "{\"title\":\"Task\",\"status\":\"completed\"}");
        await WriteFileEntryAsync(provider, Path.Combine(list, "t1", "content.json"), "TaskListTask", "Task", null, null);
        await WriteFileAsync(provider, Path.Combine(list, "t2", "content.json"), "this is not JSON");
        await WriteFileEntryAsync(provider, Path.Combine(list, "t2", "content.json"), "TaskListTask", "Broken", null, null);

        var progress = new List<double>();
        await provider.Finalize(progress.Add, true, CancellationToken.None);

        // The broken task does not stop the others from being written
        Assert.That(File.Exists(pstPath), Is.True);
        Assert.That(new FileInfo(pstPath).Length, Is.GreaterThan(1024));
        // Two events, two contacts, a contact group and two tasks were handled
        Assert.That(progress, Has.Count.EqualTo(7));
        Assert.That(progress[^1], Is.EqualTo(1.0));
    }

    [Test]
    [Category("Office365")]
    public async Task CalendarNamedLikeAMailFolderGetsAFolderOfItsOwn()
    {
        var pstPath = Path.Combine(_folder, "shared-name.pst");
        using var provider = CreateProvider(pstPath, false);
        await provider.Initialize(CancellationToken.None);

        var mailFolder = Path.Combine(pstPath, "mailbox", "f1");
        await WriteEntryAsync(provider, mailFolder, "UserMailboxFolder", "Projekter");
        await WriteMessageAsync(provider, Path.Combine(mailFolder, "m1"), "Mail", BuildEml("Mail"), null);

        var calendar = Path.Combine(pstPath, "calendar", "group", "cal");
        await WriteEntryAsync(provider, calendar, "Calendar", "Projekter");
        const string time = "{\"dateTime\":\"2026-03-02T08:00:00.0000000\",\"timeZone\":\"UTC\"}";
        await WriteEntryAsync(provider, Path.Combine(calendar, "e1"), "CalendarEvent", "Event");
        await WriteFileAsync(provider, Path.Combine(calendar, "e1", "content.json"), "{\"id\":\"e1\",\"type\":\"singleInstance\",\"subject\":\"Event\",\"start\":" + time + ",\"end\":" + time + "}");

        await provider.Finalize(null, true, CancellationToken.None);

        // Folder names are stored as UTF-16 text in the data file
        var content = File.ReadAllBytes(pstPath);
        Assert.That(content.AsSpan().IndexOf(Encoding.Unicode.GetBytes("Projekter (Calendar)")), Is.GreaterThanOrEqualTo(0), "The calendar must not share the folder of the mail");
    }

    [Test]
    [Category("Office365")]
    public async Task ExistingDataFileRequiresOverwrite()
    {
        var pstPath = Path.Combine(_folder, "existing.pst");
        await File.WriteAllTextAsync(pstPath, "existing");

        using (var provider = CreateProvider(pstPath, false))
            Assert.ThrowsAsync<UserInformationException>(() => provider.Initialize(CancellationToken.None));

        using (var provider = CreateProvider(pstPath, true))
            await provider.Initialize(CancellationToken.None);
    }

    [Test]
    [Category("Office365")]
    public async Task NoMailWritesNoDataFile()
    {
        var pstPath = Path.Combine(_folder, "none.pst");
        using var provider = CreateProvider(pstPath, false);
        await provider.Initialize(CancellationToken.None);
        await WriteFileAsync(provider, Path.Combine(pstPath, "settings.json"), "{}");
        await provider.Finalize(null, true, CancellationToken.None);

        Assert.That(File.Exists(pstPath), Is.False);
    }
}
