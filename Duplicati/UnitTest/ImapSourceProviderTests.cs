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
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.IMAP;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// An IMAP mailbox can be backed up as a source (issue #8308). These tests run the source
/// against a stand-in for the server, and check the tree the backup sees and the reads that
/// reach the server.
/// </summary>
[TestFixture]
[Category("SourceProvider")]
public class ImapSourceProviderTests
{
    private const string Url = "imap://mail.example.com/?auth-username=user&auth-password=secret";
    private static readonly string Mount = Path.Combine(Path.GetTempPath(), "imap-source") + Path.DirectorySeparatorChar;
    private static readonly DateTimeOffset Received = new(2026, 12, 1, 8, 30, 0, TimeSpan.Zero);

    /// <summary>
    /// A server with a few folders, that records the messages it is asked for
    /// </summary>
    private sealed class FakeSession : IImapSession
    {
        public readonly List<ImapFolderInfo> Folders =
        [
            new("INBOX", '/', true),
            new("Work", '/', false),
            new("Work/Projects", '/', true),
            new("Odd: name.", '/', true),
        ];

        public readonly Dictionary<string, ImapFolderContents> Contents = new()
        {
            ["INBOX"] = new(7, [new(1, 11, Received), new(5, 12, null)]),
            ["Work/Projects"] = new(9, [new(42, 13, Received)]),
            ["Odd: name."] = new(3, []),
        };

        public readonly ConcurrentQueue<(string Folder, uint UidValidity, uint Uid)> Reads = new();
        public bool Disposed { get; private set; }

        public static string Body(string folder, uint uid) => $"Subject: {folder} {uid}\r\n\r\nbody\r\n";

        public Task<IReadOnlyList<ImapFolderInfo>> ListFoldersAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<ImapFolderInfo>>(Folders);

        public Task<ImapFolderContents> ListMessagesAsync(string folder, CancellationToken cancellationToken)
            => Task.FromResult(Contents[folder]);

        public Task<Stream> OpenMessageAsync(string folder, uint uidValidity, uint uid, CancellationToken cancellationToken)
        {
            Reads.Enqueue((folder, uidValidity, uid));
            return Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(Body(folder, uid))));
        }

        public void Dispose() => Disposed = true;
    }

    private static async Task<ImapSourceProvider> CreateAsync(FakeSession session, string url = Url)
    {
        var provider = new ImapSourceProvider(url, Mount, QueryOptions(url), _ => session);
        await provider.InitializeAsync(CancellationToken.None);
        return provider;
    }

    /// <summary>
    /// Lists every entry below an entry as its path relative to the mountpoint, with "/" between the levels
    /// </summary>
    private static async Task WalkAsync(ISourceProviderEntry entry, List<ISourceProviderEntry> found)
    {
        await foreach (var child in entry.Enumerate(CancellationToken.None))
        {
            found.Add(child);
            if (child.IsFolder)
                await WalkAsync(child, found);
        }
    }

    private static string Relative(ISourceProviderEntry entry)
        => entry.Path.Substring(Mount.Length).Replace(Path.DirectorySeparatorChar, '/');

    [Test]
    public async Task EachFolderIsAFolderAndEachMessageAFileAsync()
    {
        var session = new FakeSession();
        using var provider = await CreateAsync(session);
        var root = await provider.EnumerateAsync(CancellationToken.None).SingleAsync();
        Assert.That(root.IsRootEntry && root.IsFolder, Is.True);
        Assert.That(root.Path, Is.EqualTo(Mount));

        var found = new List<ISourceProviderEntry>();
        await WalkAsync(root, found);

        Assert.That(found.Select(Relative), Is.EquivalentTo(new[]
        {
            "INBOX/", "INBOX/1.eml", "INBOX/5.eml",
            "Work/", "Work/Projects/", "Work/Projects/42.eml",
            // The colon and the dot at the end cannot be in a file name on Windows
            "Odd%3A name%2E/",
        }));

        var message = found.Single(x => Relative(x) == "INBOX/1.eml");
        Assert.That((message.Size, message.LastModificationUtc), Is.EqualTo((11L, Received.UtcDateTime)));
        Assert.That(await message.GetMinorMetadata(CancellationToken.None), Does.ContainKey(ImapSourceProvider.MetadataUid).WithValue("1"));
        Assert.That(await found.Single(x => Relative(x) == "INBOX/").GetMinorMetadata(CancellationToken.None), Does.ContainKey(ImapSourceProvider.MetadataUidValidity).WithValue("7"));
    }

    [Test]
    public async Task AMessageIsReadByItsFolderAndUniqueIdAsync()
    {
        var session = new FakeSession();
        using var provider = await CreateAsync(session);
        var entry = await provider.GetEntryAsync(Mount + Path.Combine("Work", "Projects", "42.eml"), false, CancellationToken.None);
        Assert.That(entry, Is.Not.Null);

        using var stream = await entry!.OpenRead(CancellationToken.None);
        using var reader = new StreamReader(stream);
        Assert.That(await reader.ReadToEndAsync(), Is.EqualTo(FakeSession.Body("Work/Projects", 42)));
        Assert.That(session.Reads.Single(), Is.EqualTo(("Work/Projects", 9u, 42u)));
    }

    [Test]
    public async Task AnEntryIsFoundByItsPathAsync()
    {
        using var provider = await CreateAsync(new FakeSession());

        Assert.That((await provider.GetEntryAsync(Mount + "INBOX", true, CancellationToken.None))?.IsFolder, Is.True);
        Assert.That(await provider.GetEntryAsync(Mount + "INBOX", false, CancellationToken.None), Is.Null);
        Assert.That(await provider.GetEntryAsync(Mount + Path.Combine("INBOX", "2.eml"), false, CancellationToken.None), Is.Null);
    }

    [TestCase("Work", '/', new[] { "Projects/", "Projects/42.eml" })]
    [TestCase("Work/Projects", '/', new[] { "42.eml" })]
    // A server that separates the levels with a dot is given the folder with a slash in the URL
    [TestCase("Work/Projects", '.', new[] { "42.eml" })]
    public async Task TheUrlPathPicksTheFolderToBackUpAsync(string folder, char separator, string[] expected)
    {
        var session = new FakeSession();
        if (separator != '/')
        {
            session.Folders.Clear();
            session.Folders.AddRange([new("INBOX", separator, true), new("Work", separator, false), new("Work.Projects", separator, true)]);
            session.Contents["Work.Projects"] = session.Contents["Work/Projects"];
        }

        using var provider = await CreateAsync(session, $"imap://mail.example.com/{folder}?auth-username=user&auth-password=secret");
        var found = new List<ISourceProviderEntry>();
        await WalkAsync(await provider.EnumerateAsync(CancellationToken.None).SingleAsync(), found);

        Assert.That(found.Select(Relative), Is.EquivalentTo(expected));
    }

    [Test]
    public void AMissingFolderIsReported()
    {
        var ex = Assert.ThrowsAsync<UserInformationException>(() => CreateAsync(new FakeSession(), "imap://mail.example.com/Nope?auth-username=user&auth-password=secret"));
        Assert.That(ex!.HelpID, Is.EqualTo("ImapRootFolderNotFound"));
    }

    [TestCase("imap://mail.example.com/?auth-username=u&auth-password=p", 143)]
    [TestCase("imap://mail.example.com/?auth-username=u&auth-password=p&use-ssl=true", 993)]
    [TestCase("imap://mail.example.com:1143/?auth-username=u&auth-password=p&use-ssl=true", 1143)]
    public void ThePortFollowsTheTlsOption(string url, int port)
    {
        var options = ImapOptions.Parse(url, QueryOptions(url));
        Assert.That((options.Host, options.Port, options.Username, options.Password), Is.EqualTo(("mail.example.com", port, "u", "p")));
        Assert.That(options.ToString(), Does.Not.Contain("p@").And.Not.Contain("Password"));
    }

    [Test]
    public void ASourceWithoutCredentialsIsRefused()
    {
        var ex = Assert.Throws<UserInformationException>(() => ImapOptions.Parse("imap://mail.example.com/", new Dictionary<string, string?>()));
        Assert.That(ex!.HelpID, Is.EqualTo("ImapMissingCredentials"));
    }

    [Test]
    public async Task TheLoaderCreatesTheSourceFromTheUrlAsync()
    {
        Assert.That(SourceProviderLoader.Keys, Does.Contain(ImapOptions.Scheme));
        using var provider = await SourceProviderLoader.CreateSourceProviderAsync(Url, Mount, new Dictionary<string, string?>(), CancellationToken.None);
        Assert.That(provider, Is.InstanceOf<ImapSourceProvider>());
        Assert.That(provider!.MountedPath, Is.EqualTo(Mount));
    }

    private static Dictionary<string, string?> QueryOptions(string url)
    {
        var uri = new Library.Utility.RelaxedUri(url);
        return uri.QueryParameters.AllKeys.Where(x => x != null).ToDictionary(x => x!, x => (string?)uri.QueryParameters[x]);
    }
}
