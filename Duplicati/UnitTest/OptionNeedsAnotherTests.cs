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
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Some options do nothing unless another option is set as well, and setting one alone
/// went by without a word (#1521). The backup warns about it now.
/// </summary>
public class OptionNeedsAnotherTests : BasicSetupHelper
{
    /// <summary>
    /// Stands for the source folder in the values below, which is only known when a test runs
    /// </summary>
    private const string DataFolder = "{data}";

    /// <summary>
    /// Each option that needs another, with a value that is in effect, and the option it needs
    /// with a value that turns it on. A boolean given without a value is on.
    /// </summary>
    private static IEnumerable<TestCaseData> OptionsThatNeedAnother()
    {
        yield return new TestCaseData("retention-policy-minimum-versions=3", "retention-policy=1W:1D").SetName("RetentionPolicyMinimumVersions");
        yield return new TestCaseData($"deleted-files={DataFolder}/gone.txt", $"changed-files={DataFolder}/file.txt").SetName("DeletedFiles");
        yield return new TestCaseData("sync-snapshot-disable-hardlinks=true", "sync-snapshot-folders=true").SetName("SyncSnapshotDisableHardlinks");
        yield return new TestCaseData("sync-keep-snapshots=2", "sync-snapshot-folders").SetName("SyncKeepSnapshots");
    }

    /// <summary>
    /// Runs a backup with the given options and returns the warnings about options that need another
    /// </summary>
    /// <param name="options">The options, as name=value or a bare name</param>
    /// <returns>The warnings</returns>
    private async Task<string[]> BackupWarningsAsync(params string[] options)
    {
        var testopts = TestOptions;
        foreach (var option in options)
        {
            var parts = option.Replace(DataFolder, DATAFOLDER).Split('=', 2);
            testopts[parts[0]] = parts.Length > 1 ? parts[1] : "";
        }

        using var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null);
        var results = await c.BackupAsync(new[] { DATAFOLDER });
        Assert.That(results.Errors, Is.Empty);

        return results.Warnings.Where(x => x.Contains("OptionNeedsAnother")).ToArray();
    }

    private static string NameOf(string option)
        => option.Split('=')[0];

    [SetUp]
    public void WriteSource()
        => File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "data");

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(OptionsThatNeedAnother))]
    public async Task AnOptionWithoutTheOneItNeedsWarns(string option, string needed)
    {
        var warnings = await BackupWarningsAsync(option);

        Assert.That(warnings, Has.Length.EqualTo(1));
        Assert.That(warnings[0], Does.Contain($"--{NameOf(option)} has no effect unless --{NameOf(needed)} is also set"));
    }

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(OptionsThatNeedAnother))]
    public async Task AnOptionTogetherWithTheOneItNeedsDoesNotWarn(string option, string needed)
    {
        Assert.That(await BackupWarningsAsync(option, needed), Is.Empty);
    }

    /// <summary>
    /// A value that changes nothing, such as the default, has nothing to warn about
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AnOptionAtItsDefaultDoesNotWarn()
    {
        Assert.That(await BackupWarningsAsync("retention-policy-minimum-versions=0", "sync-keep-snapshots=0", "sync-snapshot-disable-hardlinks=false"), Is.Empty);
    }

    /// <summary>
    /// A misspelled name in the list would never warn, so every name has to be an option
    /// </summary>
    [Test]
    [Category("Targeted")]
    public void EveryNameInTheListIsAnOption()
    {
        var names = new Library.Main.Options(new Dictionary<string, string?>()).SupportedCommands
            .Select(x => x.Name)
            .ToHashSet();

        foreach (var (option, needed) in Library.Main.Options.OptionsThatNeedAnother)
        {
            Assert.That(names, Does.Contain(option));
            Assert.That(names, Does.Contain(needed));
        }
    }
}
