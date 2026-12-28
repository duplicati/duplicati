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
using System.IO;
using System.Linq;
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

    private IFilter? m_filter;

    [SetUp]
    public void ClearFilter() => m_filter = null;

    private async Task<ISyncResults> SyncAsync(params (string Key, string Value)[] extra)
    {
        var options = new Dictionary<string, string>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["number-of-retries"] = "0",
        };
        foreach (var (key, value) in extra)
            options[key] = value;
        using var c = new Controller("file://" + TARGETFOLDER, options, null);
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
