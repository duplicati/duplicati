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
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The source can have a folder where it had a file in an earlier run. The destination still has the file.
/// </summary>
[Category("Sync")]
public class SyncFileReplacedByFolderTests : BasicSetupHelper
{
    private string Source => Path.Combine(DATAFOLDER, "source");

    /// <summary>
    /// A destination like an object store, where creating a folder only makes sure that the bucket is there
    /// </summary>
    private sealed class BucketBackend : NonFolderBackend, IBackend, IStreamingBackend
    {
        public static bool BucketFails;
        public static string? FailingFolder;
        public static readonly List<string> Changes = [];
        private readonly string m_url = "";

        public BucketBackend() { }

        public BucketBackend(string url, Dictionary<string, string> options) : base(url, options) => m_url = url;

        string IBackend.ProtocolKey => "synctestbucket";

        Task IBackend.CreateFolderAsync(CancellationToken cancelToken)
            => BucketFails || (FailingFolder != null && m_url.TrimEnd('/').EndsWith("/" + FailingFolder, StringComparison.Ordinal)) ? Task.FromException(new UnauthorizedAccessException("No access to the bucket")) : Task.CompletedTask;

        async IAsyncEnumerable<IFileEntry> IBackend.ListAsync([EnumeratorCancellation] CancellationToken cancelToken)
        {
            List<IFileEntry> entries = [];
            try { entries = await ListAsync(cancelToken).ToListAsync(cancelToken); }
            catch (FolderMissingException) { }
            foreach (var entry in entries)
                yield return entry;
        }

        Task IBackend.DeleteAsync(string remotename, CancellationToken cancelToken)
        {
            Changes.Add("delete " + remotename);
            return DeleteAsync(remotename, cancelToken);
        }

        async Task IStreamingBackend.PutAsync(string remotename, Stream stream, CancellationToken cancelToken)
        {
            Changes.Add("put " + remotename);
            try { await CreateFolderAsync(cancelToken); }
            catch (FolderAreadyExistedException) { }
            await PutAsync(remotename, stream, cancelToken);
        }
    }

    private IFilter? m_filter;
    private string m_scheme = "file";

    [SetUp]
    public void ResetDestination()
    {
        m_filter = null;
        m_scheme = "file";
        BucketBackend.BucketFails = false;
        BucketBackend.FailingFolder = null;
        BucketBackend.Changes.Clear();
    }

    private async Task<ISyncResults> SyncAsync(params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["number-of-retries"] = "0",
            ["dbpath"] = DBFILE,
        };
        foreach (var (key, value) in extra)
            options[key] = value;
        using var c = new Controller(m_scheme + "://" + TARGETFOLDER, options, null);
        return await c.SyncAsync([Source], m_filter);
    }

    private void WriteSource(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Source, path))!);
        File.WriteAllText(Path.Combine(Source, path), content);
    }

    private IEnumerable<string> TargetFiles
        => Directory.GetFiles(TARGETFOLDER, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(TARGETFOLDER, x).Replace('\\', '/'));

    /// <summary>
    /// Synchronizes a file, and replaces it with a folder that has the same name
    /// </summary>
    private async Task ReplaceFileAsync(params (string Key, string Value)[] options)
    {
        WriteSource("item", "file");
        WriteSource("z/old.txt", "old");
        Assert.That((await SyncAsync(options)).Warnings, Is.Empty);
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item", "z/old.txt" }));

        File.Delete(Path.Combine(Source, "item"));
        WriteSource("item/a.txt", "a");
        WriteSource("item/sub/b.txt", "b");
        WriteSource("z/new.txt", "new");
    }

    [Test]
    public async Task TheFileIsDeletedFirstAsync([Values("UseRemoteState", "UseLocalState")] string stateMode)
    {
        (string, string)[] options = [("sync-then-delete", "true"), ("sync-remote-state", stateMode)];
        await ReplaceFileAsync(options);

        var dryRun = await SyncAsync([.. options, ("dry-run", "true")]);
        Assert.That(dryRun.Warnings, Is.Empty);
        Assert.That(dryRun.Errors, Is.Empty);
        Assert.That(dryRun.FilesDeleted, Is.EqualTo(1), "The file is counted once");
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item", "z/old.txt" }));

        var result = await SyncAsync(options);
        Assert.That(result.Warnings, Is.Empty);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.FilesDeleted, Is.EqualTo(1));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item/a.txt", "item/sub/b.txt", "z/new.txt", "z/old.txt" }));

        var last = await SyncAsync(options);
        Assert.That(last.FilesUploaded + last.FilesDeleted, Is.Zero, "The next run has nothing to do");
    }

    /// <summary>
    /// A dry run cannot try to create the folder. When the file is kept, it says that the file may be in the way,
    /// as the run itself then skips the folder on a destination that cannot have both.
    /// </summary>
    [Test]
    public async Task ADryRunWarnsAboutAFileThatIsKeptAsync([Values("UseRemoteState", "UseLocalState")] string stateMode)
    {
        (string, string)[] options = [("sync-remote-state", stateMode)];
        await ReplaceFileAsync(options);

        var dryRun = await SyncAsync([.. options, ("dry-run", "true")]);
        Assert.That(dryRun.Errors, Is.Empty);
        Assert.That(dryRun.Warnings.Count(), Is.EqualTo(1), string.Join(Environment.NewLine, dryRun.Warnings));
        Assert.That(dryRun.Warnings.Count(x => x.Contains("FolderMayBeBlockedByFile") && x.Contains("item")), Is.EqualTo(1));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item", "z/old.txt" }));

        var result = await SyncAsync(options);
        Assert.That(result.Warnings.Count(x => x.Contains("FolderBlockedByFile")), Is.EqualTo(1));
    }

    /// <summary>
    /// A file that does not prevent the folder is deleted after the uploads
    /// </summary>
    [Test]
    public async Task TheFileIsNotDeletedFirstWhenTheDestinationCanHaveBothAsync()
    {
        await ReplaceFileAsync();
        WriteSource("root.txt", "root");
        Library.DynamicLoader.BackendLoader.AddBackend(new BucketBackend());
        m_scheme = "synctestbucket";

        var result = await SyncAsync(("sync-then-delete", "true"));
        Assert.That(result.Warnings, Is.Empty);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(BucketBackend.Changes.Take(2), Is.EqualTo(new[] { "put root.txt", "delete item" }));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "root.txt", "item/a.txt", "item/sub/b.txt", "z/new.txt", "z/old.txt" }));
    }

    /// <summary>
    /// A destination can refuse to create any folder, also one that exists, as WebDAV does. That says nothing
    /// about the folder that holds the file, so the file is kept and the other folders are still synchronized.
    /// </summary>
    [Test]
    public async Task TheFileIsKeptWhenTheDestinationRefusesEveryFolderAsync([Values("UseRemoteState", "UseLocalState")] string stateMode)
    {
        (string, string)[] options = [("sync-then-delete", "true"), ("sync-remote-state", stateMode)];
        await ReplaceFileAsync(options);
        WriteSource("root.txt", "root");
        Library.DynamicLoader.BackendLoader.AddBackend(new BucketBackend());
        m_scheme = "synctestbucket";
        BucketBackend.BucketFails = true;

        var result = await SyncAsync(options);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Warnings.Count(x => x.Contains("FolderBlockedByFile") && x.Contains("No access to the bucket")), Is.EqualTo(1));
        Assert.That(result.Warnings.Count(x => x.Contains("SyncIncomplete") && x.Contains("2 files could not be uploaded")), Is.EqualTo(1));
        Assert.That(BucketBackend.Changes, Is.EqualTo(new[] { "put root.txt", "put new.txt" }));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "root.txt", "item", "z/new.txt", "z/old.txt" }));
        Assert.That(File.ReadAllText(Path.Combine(TARGETFOLDER, "item")), Is.EqualTo("file"));
    }

    /// <summary>
    /// The folder can fail for a reason that has nothing to do with the file, such as the permissions for its path
    /// </summary>
    [Test]
    public async Task TheFileIsKeptWhenOnlyItsFolderFailsForAnotherReasonAsync()
    {
        await ReplaceFileAsync();
        Library.DynamicLoader.BackendLoader.AddBackend(new BucketBackend());
        m_scheme = "synctestbucket";
        BucketBackend.FailingFolder = "item";

        var result = await SyncAsync(("sync-then-delete", "true"));
        Assert.That(BucketBackend.Changes, Is.EqualTo(new[] { "put new.txt" }));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item", "z/new.txt", "z/old.txt" }));
        Assert.That(File.ReadAllText(Path.Combine(TARGETFOLDER, "item")), Is.EqualTo("file"));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Warnings.Count(x => x.Contains("FolderBlockedByFile") && x.Contains("No access to the bucket")), Is.EqualTo(1));
        Assert.That(result.Warnings.Count(x => x.Contains("SyncIncomplete")), Is.EqualTo(1));
    }

    /// <summary>
    /// Only the folder is skipped when the file must be kept, and the run does not count as complete
    /// </summary>
    [Test]
    public async Task TheOtherFoldersAreSynchronizedWhenTheFileIsKeptAsync([Values] bool excludedByFilter)
    {
        await ReplaceFileAsync();

        // The filter matches the file on the destination, but not the folder of the source
        if (excludedByFilter)
            m_filter = new FilterExpression(Path.Combine(Source, "item"), false);
        var result = await SyncAsync(("sync-then-delete", excludedByFilter ? "true" : "false"));
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Warnings.Count(x => x.Contains("FolderBlockedByFile")), Is.EqualTo(1));
        Assert.That(result.Warnings.Count(x => x.Contains("SyncIncomplete") && x.Contains("2 files could not be uploaded")), Is.EqualTo(1));
        Assert.That(TargetFiles, Is.EquivalentTo(new[] { "item", "z/new.txt", "z/old.txt" }));
    }
}
