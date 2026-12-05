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
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A report module does nothing without a destination, so its other options had no effect
/// without a word (#1521). The backup warns about them now, but not about values from the
/// server-wide settings, which are meant for many jobs.
/// </summary>
public class OptionActivatedModuleTests : BasicSetupHelper
{
    /// <summary>
    /// An option of each report module, and the warning it gives without a destination
    /// </summary>
    private static IEnumerable<TestCaseData> ModuleOptionsWithoutDestination()
    {
        yield return new TestCaseData("send-mail-subject=x", "--send-mail-subject has no effect unless --send-mail-to is also set").SetName("SendMail");
        yield return new TestCaseData("send-xmpp-message=x", "--send-xmpp-message has no effect unless --send-xmpp-to is also set").SetName("SendXmpp");
        yield return new TestCaseData("send-telegram-bot-id=x", "--send-telegram-bot-id has no effect unless --send-telegram-channel-id is also set").SetName("SendTelegram");
        yield return new TestCaseData("send-http-verb=PUT", "--send-http-verb has no effect unless one of --send-http-url, --send-http-form-urls, --send-http-json-urls is also set").SetName("SendHttp");
        yield return new TestCaseData("http-report-status-interval=1m", "--http-report-status-interval has no effect unless --http-report-status-url is also set").SetName("HttpReportStatus");
        yield return new TestCaseData("prometheus-job=x", "--prometheus-job has no effect unless one of --prometheus-textfile, --prometheus-pushgateway-url is also set").SetName("Prometheus");
    }

    /// <summary>
    /// Runs a backup with the given options and returns the warnings about options without effect
    /// </summary>
    /// <param name="options">The options, as name=value</param>
    /// <returns>The warnings</returns>
    private async Task<string[]> BackupWarningsAsync(params string[] options)
    {
        var testopts = TestOptions;
        foreach (var option in options)
        {
            var parts = option.Replace("{temp}", BASEFOLDER).Split('=', 2);
            testopts[parts[0]] = parts.Length > 1 ? parts[1] : "";
        }

        using var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null);
        var results = await c.BackupAsync(new[] { DATAFOLDER });

        return results.Warnings.Where(x => x.Contains("OptionNeedsAnother") || x.Contains("OptionOverriddenByAnother")).ToArray();
    }

    [SetUp]
    public void WriteSource()
        => File.WriteAllText(Path.Combine(DATAFOLDER, "file.txt"), "data");

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(ModuleOptionsWithoutDestination))]
    public async Task AModuleOptionWithoutADestinationWarns(string option, string warning)
    {
        var warnings = await BackupWarningsAsync(option);

        Assert.That(warnings, Has.Length.EqualTo(1));
        Assert.That(warnings[0], Does.Contain(warning));
    }

    /// <summary>
    /// With a destination, the module uses its options. The Prometheus text file is written
    /// locally, so the module runs without anything to reach.
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AModuleOptionWithADestinationDoesNotWarn()
    {
        Assert.That(await BackupWarningsAsync("prometheus-job=x", "prometheus-textfile={temp}/metrics.prom"), Is.Empty);
    }

    /// <summary>
    /// A value from the server-wide settings is meant for many jobs, so the jobs without a
    /// destination do not warn about it
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AValueFromTheServerSettingsDoesNotWarn()
    {
        var fromServer = Library.Main.Options.OPTIONS_FROM_SERVER_SETTINGS_OPTION;

        Assert.That(await BackupWarningsAsync("send-mail-subject=x", $"{fromServer}=send-mail-subject"), Is.Empty);
        Assert.That(await BackupWarningsAsync("retention-policy-minimum-versions=3", $"{fromServer}=retention-policy-minimum-versions"), Is.Empty);
        Assert.That(await BackupWarningsAsync("truncate-before-delete=true", "soft-delete-prefix=deleted-", $"{fromServer}=truncate-before-delete"), Is.Empty);
    }

    /// <summary>
    /// A value from the server-wide settings still counts as set for the options that need it,
    /// and an option the job sets is still warned about when a server-wide value overrides it
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AValueFromTheServerSettingsStillCounts()
    {
        var fromServer = Library.Main.Options.OPTIONS_FROM_SERVER_SETTINGS_OPTION;

        Assert.That(await BackupWarningsAsync("send-mail-subject=x", "send-mail-to=someone@example.invalid", "send-mail-level=Fatal", $"{fromServer}=send-mail-to,send-mail-level"), Is.Empty);
        Assert.That(await BackupWarningsAsync("truncate-before-delete=true", "soft-delete-prefix=deleted-", $"{fromServer}=soft-delete-prefix"), Has.Length.EqualTo(1));
    }

    /// <summary>
    /// The server passes the options that neither the job nor the run sets
    /// </summary>
    [Test]
    [Category("Targeted")]
    public void TheServerPassesTheOptionsOnlyItsSettingsSet()
    {
        var common = new Dictionary<string, string?> { ["send-mail-url"] = "smtp://example.invalid", ["send-mail-subject"] = "a", ["keep-versions"] = "3", ["send-mail-to"] = "x" };
        var backup = new Backup
        {
            ID = "1",
            Name = "test",
            TargetURL = "file://test",
            Sources = [],
            Settings = [new Setting { Name = "send-mail-subject", Value = "b", Filter = "" }, new Setting { Name = "--keep-versions", Value = "4", Filter = "" }]
        };

        var names = Runner.GetOptionsFromServerSettings(common, backup, new Dictionary<string, string?> { ["send-mail-to"] = "y" });

        Assert.That(names, Is.EquivalentTo(new[] { "send-mail-url" }));
    }

    /// <summary>
    /// The options of a parity module are only known when a parity module is chosen, so
    /// without one they are already reported as unsupported
    /// </summary>
    [Test]
    [Category("Targeted")]
    public async Task AParityOptionWithoutAParityModuleIsReportedAsUnsupported()
    {
        var testopts = TestOptions;
        testopts["parity-redundancy-level"] = "10";

        using var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null);
        var results = await c.BackupAsync(new[] { DATAFOLDER });

        Assert.That(results.Warnings.Where(x => x.Contains("--parity-redundancy-level")), Has.Some.Contains("-UnsupportedOption]"));
    }
}
