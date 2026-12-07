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
/// Some options do nothing when another option is set as well, and setting both went by
/// without a word (#1521). The backup warns about it now.
/// </summary>
public class OptionOverriddenByAnotherTests : BasicSetupHelper
{
    /// <summary>
    /// Each option that another overrides, with a value that is in effect, and the option that
    /// overrides it with a value that turns it on
    /// </summary>
    private static IEnumerable<TestCaseData> OptionsOverriddenByAnother()
    {
        yield return new TestCaseData("throttle-disabled-backends=file", "throttle-disabled=true").SetName("ThrottleDisabledBackends");
        yield return new TestCaseData("truncate-before-delete=true", "soft-delete-prefix=deleted-").SetName("TruncateBeforeDelete");
        yield return new TestCaseData("restore-sparse-files=true", "restore-preallocate-size").SetName("RestoreSparseFiles");
    }

    /// <summary>
    /// Runs a backup with the given options and returns the warnings about options that another overrides
    /// </summary>
    /// <param name="options">The options, as name=value or a bare name</param>
    /// <returns>The warnings</returns>
    private async Task<string[]> BackupWarningsAsync(params string[] options)
    {
        var testopts = TestOptions;
        foreach (var option in options)
        {
            var parts = option.Split('=', 2);
            testopts[parts[0]] = parts.Length > 1 ? parts[1] : "";
        }

        using var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null);
        var results = await c.BackupAsync(new[] { DATAFOLDER });
        Assert.That(results.Errors, Is.Empty);

        return results.Warnings.Where(x => x.Contains("OptionOverriddenByAnother")).ToArray();
    }

    private static string NameOf(string option)
        => option.Split('=')[0];

    [SetUp]
    public void WriteSource()
        => File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "data");

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(OptionsOverriddenByAnother))]
    public async Task AnOptionTogetherWithTheOneThatOverridesItWarns(string option, string overriding)
    {
        var warnings = await BackupWarningsAsync(option, overriding);

        Assert.That(warnings, Has.Length.EqualTo(1));
        Assert.That(warnings[0], Does.Contain($"--{NameOf(option)} has no effect when --{NameOf(overriding)} is also set"));
    }

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(OptionsOverriddenByAnother))]
    public async Task AnOptionAloneDoesNotWarn(string option, string overriding)
    {
        Assert.That(await BackupWarningsAsync(option), Is.Empty);
    }

    /// <summary>
    /// The overriding option turned off overrides nothing
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AnOverridingOptionThatIsOffDoesNotWarn()
    {
        Assert.That(await BackupWarningsAsync("restore-sparse-files=true", "restore-preallocate-size=false", "truncate-before-delete=true", "soft-delete-prefix="), Is.Empty);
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

        foreach (var (option, overriding) in Library.Main.Options.OptionsOverriddenByAnother)
        {
            Assert.That(names, Does.Contain(option));
            Assert.That(names, Does.Contain(overriding));
        }
    }
}
