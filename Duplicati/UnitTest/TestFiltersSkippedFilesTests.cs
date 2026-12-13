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
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// test-filters counts only the files a backup would take
/// </summary>
public class TestFiltersSkippedFilesTests : BasicSetupHelper
{
    [SetUp]
    public void WriteFiles()
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "small.txt"), new byte[100]);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "middle.txt"), new byte[2000]);
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "large.txt"), new byte[8000]);
    }

    private async Task<ITestFilterResults> TestFiltersAsync(Dictionary<string, string?> extraOptions)
    {
        var options = new Dictionary<string, string?>(TestOptions);
        foreach (var option in extraOptions)
            options[option.Key] = option.Value;

        // TestFilterAsync sends the messages of the file enumeration to the sink, so it needs one
        using var c = new Controller("file://" + TARGETFOLDER, options, new SilentSink());
        return await c.TestFilterAsync([DATAFOLDER]);
    }

    [Test]
    [Category("Targeted")]
    public async Task WithoutSkipOptionsAllFilesAreCounted()
    {
        var res = await TestFiltersAsync([]);

        Assert.That(res.FileCount, Is.EqualTo(3));
        Assert.That(res.FileSize, Is.EqualTo(10100));
    }

    [Test]
    [Category("Targeted")]
    public async Task FilesSkippedBySizeAreNotCounted()
    {
        var res = await TestFiltersAsync(new() { ["skip-files-smaller-than"] = "1kb", ["skip-files-larger-than"] = "4kb" });

        Assert.That(res.FileCount, Is.EqualTo(1));
        Assert.That(res.FileSize, Is.EqualTo(2000));
    }

    [Test]
    [Category("Targeted")]
    public async Task FilesSkippedBySizeAreNotInTheFileTypes()
    {
        File.Move(Path.Combine(DATAFOLDER, "small.txt"), Path.Combine(DATAFOLDER, "small.log"));
        File.Move(Path.Combine(DATAFOLDER, "large.txt"), Path.Combine(DATAFOLDER, "large.etl"));

        var res = await TestFiltersAsync(new() { ["skip-files-smaller-than"] = "1kb", ["skip-files-larger-than"] = "4kb" });

        var types = res.FileExtensions.Select(x => (x.Extension, x.FileCount, x.FileSize)).ToList();
        Assert.That(types, Is.EqualTo(new[] { (".txt", 1L, 2000L) }));
    }

    [Test]
    [Category("Targeted")]
    public async Task FilesSkippedByModifiedTimeAreNotCounted()
    {
        File.SetLastWriteTimeUtc(Path.Combine(DATAFOLDER, "large.txt"), new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        var res = await TestFiltersAsync(new() { ["skip-files-modified-before"] = "2010-01-01" });

        Assert.That(res.FileCount, Is.EqualTo(2));
        Assert.That(res.FileSize, Is.EqualTo(2100));
    }

    private sealed class SilentSink : IMessageSink
    {
        public void BackendEvent(BackendActionType action, BackendEventType type, string? path, long size) { }
        public void SetBackendProgress(IBackendProgress progress) { }
        public void SetOperationProgress(IOperationProgress progress) { }
        public void WriteMessage(Library.Logging.LogEntry entry) { }
    }
}
