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
using Duplicati.Library.Main.Operation.Sync;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A destination that cannot be used must not stop a sync with snapshot folders to the others
/// </summary>
[Category("Sync")]
public class SyncSnapshotOfflineDestinationTests : BasicSetupHelper
{
    private string First => Path.Combine(TARGETFOLDER, "first");
    private string Second => Path.Combine(TARGETFOLDER, "second");

    private async Task<ISyncResults> SyncAsync(params string[] sources)
    {
        var options = new Dictionary<string, string?>
        {
            ["no-encryption"] = "true",
            ["snapshot-policy"] = "off",
            ["number-of-retries"] = "0",
            [Options.SYNC_SNAPSHOT_FOLDERS_OPTION] = "true",
            ["remote-sync-json-config"] = $$"""{"destinations": [{"url": "file://{{Second.Replace("\\", "/")}}"}]}""",
        };
        using var c = new Controller("file://" + First, options, null);
        return await c.SyncAsync(sources, null);
    }

    private static void AssertCompleted(string target, params string[] files)
    {
        var snapshot = Path.Combine(target, File.ReadAllText(Path.Combine(target, SyncSnapshotLayout.MarkerFileName)).Trim());
        Assert.That(
            Directory.GetFiles(snapshot, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(snapshot, x).Replace('\\', '/')),
            Is.EquivalentTo(files));
    }

    [Test]
    public async Task ADestinationThatCannotBeReadIsSkippedAsync([Values] bool firstIsOffline, [Values] bool twoSources)
    {
        var sources = (twoSources ? new[] { "a", "b" } : ["a"]).Select(x => Path.Combine(DATAFOLDER, x)).ToArray();
        foreach (var source in sources)
        {
            Directory.CreateDirectory(Path.Combine(source, "sub"));
            File.WriteAllText(Path.Combine(source, "sub", "file.txt"), "data");
        }

        // The folder cannot be listed or created where a file is
        var (offline, online) = firstIsOffline ? (First, Second) : (Second, First);
        File.WriteAllText(offline, "");
        Directory.CreateDirectory(online);

        var result = await SyncAsync(sources);
        Assert.That(result.Errors.Count(x => x.Contains("SyncTargetFailed")), Is.EqualTo(1), string.Join("\n", result.Errors));
        AssertCompleted(online, twoSources ? ["a/sub/file.txt", "b/sub/file.txt"] : ["sub/file.txt"]);
    }

    [Test]
    public void TheCommandLineReturnsAnErrorWhenTheDestinationIsOffline([Values] bool offline)
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "data");
        if (offline)
            File.WriteAllText(First, "");
        else
            Directory.CreateDirectory(First);

        using var output = new StringWriter();
        var exitCode = CommandLine.Program.RunCommandLine(output, output, _ => { }, [
            "sync", "file://" + First, DATAFOLDER, "--no-encryption=true", "--snapshot-policy=off",
            "--number-of-retries=0", $"--{Options.SYNC_SNAPSHOT_FOLDERS_OPTION}=true"]);
        Assert.That(exitCode, Is.EqualTo(offline ? 3 : 0), output.ToString());
    }

    [Test]
    public async Task ASnapshotThatCannotBeCompletedDoesNotStopTheOthersAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "data");
        // The marker of the latest snapshot cannot be written where a folder is
        Directory.CreateDirectory(Path.Combine(First, SyncSnapshotLayout.MarkerFileName));
        Directory.CreateDirectory(Second);

        var result = await SyncAsync(DATAFOLDER);
        Assert.That(result.Errors.Count(x => x.Contains("SyncTargetFailed")), Is.EqualTo(1), string.Join("\n", result.Errors));
        AssertCompleted(Second, "file.txt");
    }
}
