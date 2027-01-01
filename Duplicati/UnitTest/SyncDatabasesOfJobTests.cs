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

using System.IO;
using System.Linq;
using Duplicati.Library.Main.Operation;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The sync databases of a job are found by their name, next to the database of the job
/// </summary>
[TestFixture]
public class SyncDatabasesOfJobTests
{
    [Test]
    [Category("Targeted")]
    public void OnlyTheSyncDatabasesOfTheJobAreFound()
    {
        using var folder = new Library.Utility.TempFolder();
        var names = new[]
        {
            "JOB.sqlite",
            "JOB-sync-0123456789abcdef.sqlite",
            "JOB-sync-fedcba9876543210.sqlite",
            // Not the name of a sync database
            "JOB-sync-notes.sqlite",
            "JOB-sync-0123456789abcdef.sqlite.bak",
            "JOB-sync-0123456789abcdef0.sqlite",
            // Another job
            "JOB2-sync-0123456789abcdef.sqlite",
            "OTHER.sqlite",
            "OTHER-sync-0123456789abcdef.sqlite"
        };
        foreach (var name in names)
            File.WriteAllText(Path.Combine(folder, name), "");

        var found = RemoteSyncConfig.FindSyncDatabasesOfJob(Path.Combine(folder, "JOB.sqlite"));

        Assert.That(found.Select(x => Path.GetFileName(x.Path)), Is.EqualTo(new[] { "JOB-sync-0123456789abcdef.sqlite", "JOB-sync-fedcba9876543210.sqlite" }));
        Assert.That(found.Select(x => x.Suffix), Is.EqualTo(new[] { "-sync-0123456789abcdef.sqlite", "-sync-fedcba9876543210.sqlite" }));
        Assert.That(found.Select(x => Path.GetDirectoryName(x.Path)), Is.All.EqualTo(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar)));
    }

    [Test]
    [Category("Targeted")]
    public void AJobInAMissingFolderHasNoSyncDatabases()
    {
        using var folder = new Library.Utility.TempFolder();
        Assert.That(RemoteSyncConfig.FindSyncDatabasesOfJob(Path.Combine(folder, "missing", "JOB.sqlite")), Is.Empty);
    }
}
