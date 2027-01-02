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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.SourceProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A source that does not know a timestamp stores it as zero. The restore should leave such a
/// timestamp alone and still apply the rest of the metadata.
/// </summary>
[TestFixture]
public class RestoreUnknownTimestampTests : BasicSetupHelper
{
    private static readonly DateTime KnownTime = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

    [Test]
    [Category("RestoreHandler")]
    public async Task UnknownTimestampsAreNotAppliedAsync([Values(true, false)] bool folder)
    {
        Directory.CreateDirectory(RESTOREFOLDER);
        var path = Path.Combine(RESTOREFOLDER, "entry");
        if (folder)
            Directory.CreateDirectory(path);
        else
            File.WriteAllText(path, "data");
        var written = File.GetLastWriteTimeUtc(path);

        var provider = new FileRestoreDestinationProvider(RESTOREFOLDER, false, false, false);
        await provider.WriteMetadata(path, new Dictionary<string, string?>
        {
            ["CoreLastWritetime"] = "0",
            ["CoreCreatetime"] = "0",
            ["CoreAttributes"] = (folder ? FileAttributes.Directory : FileAttributes.Normal).ToString()
        }, false, false, false, CancellationToken.None);

        Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(written));
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task AttributesAreAppliedWhenTheCreationTimeIsUnknownAsync()
    {
        Directory.CreateDirectory(RESTOREFOLDER);
        var path = Path.Combine(RESTOREFOLDER, "entry");
        File.WriteAllText(path, "data");

        var provider = new FileRestoreDestinationProvider(RESTOREFOLDER, false, false, false);
        await provider.WriteMetadata(path, new Dictionary<string, string?>
        {
            ["CoreLastWritetime"] = KnownTime.Ticks.ToString(),
            ["CoreCreatetime"] = "0",
            ["CoreAttributes"] = FileAttributes.ReadOnly.ToString()
        }, false, false, false, CancellationToken.None);

        try
        {
            Assert.That(File.GetLastWriteTimeUtc(path), Is.EqualTo(KnownTime));
            Assert.That(File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly), Is.True, "The attributes were not applied");
        }
        finally
        {
            File.SetAttributes(path, FileAttributes.Normal);
        }
    }

    [Test]
    [Category("RestoreHandler")]
    public async Task RestoringABackupOfARemoteSourceGivesNoWarningsAsync([Values(true, false)] bool legacyRestore)
    {
        // The file backend lists no creation times, and the root of the source has no times at all
        var file = Path.Combine(DATAFOLDER, "sub", "file.txt");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "data");
        File.SetLastWriteTimeUtc(file, KnownTime);

        var mountpoint = OperatingSystem.IsWindows() ? @"Z:\remote" : "/remote";
        var options = new Dictionary<string, string?>(TestOptions) { ["restore-legacy"] = legacyRestore.ToString() };
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([$"@{mountpoint}|file://{DATAFOLDER}"]));

        options["restore-path"] = RESTOREFOLDER;
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.RestoreAsync(null));

        var restored = Directory.GetFiles(RESTOREFOLDER, "file.txt", SearchOption.AllDirectories).Single();
        Assert.That(File.GetLastWriteTimeUtc(restored), Is.EqualTo(KnownTime));
    }
}
