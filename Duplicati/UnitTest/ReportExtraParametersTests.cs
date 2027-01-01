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


using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Modules.Builtin;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the extra parameters that can be added to the reports
/// </summary>
[TestFixture]
[Category("ReportHelper")]
public class ReportExtraParametersTests : BasicSetupHelper
{
    private class RecordingReportModule : ReportHelper
    {
        public string? Body { get; private set; }

        public override string Key => "test-report";
        public override string DisplayName => "Test report";
        public override string Description => "Report module used for testing";
        public override bool LoadAsDefault => false;
        public override IList<ICommandLineArgument> SupportedCommands => [];

        protected override string SubjectOptionName => "test-subject";
        protected override string BodyOptionName => "test-body";
        protected override string ActionLevelOptionName => "test-level";
        protected override string ActionOnAnyOperationOptionName => "test-any-operation";
        protected override string ActionOnOperationsOptionName => "test-operations";
        protected override string LogLevelOptionName => "test-log-level";
        protected override string LogFilterOptionName => "test-log-filter";
        protected override string LogLinesOptionName => "test-max-log-lines";
        protected override string ResultFormatOptionName => "test-result-format";
        protected override string ResultTemplateOptionName => "test-result-template";
        protected override string ExtraDataOptionName => "test-extra-parameters";

        protected override bool ConfigureModule(IDictionary<string, string?> commandlineOptions) => true;
        protected override void SendMessage(string subject, string body) => Body = body;
    }

    private static string? GetBody(string extra, string body, string format)
    {
        var module = new RecordingReportModule();
        module.Configure(new Dictionary<string, string?>
        {
            ["test-extra-parameters"] = extra,
            ["test-body"] = body,
            ["test-result-format"] = format
        });

        var url = "file://target";
        string[]? paths = [];
        module.OnStart("Backup", ref url, ref paths);
        module.OnFinish(null, new IOException("Simulated failure"));
        return module.Body;
    }

    [TestCase("""{"name":"a b","port":8080,"flag":true,"none":null}""", "a b|8080|true|")]
    [TestCase("name=a b&port=8080&flag=true", "a b|8080|true|")]
    [TestCase("""{"name":""", "|||")]
    public void ValuesAreAddedToTheText(string extra, string expected)
        => Assert.That(GetBody(extra, "%name%|%port%|%flag%|%none%", "Duplicati"), Is.EqualTo(expected));

    [Test]
    public void ValuesAreAddedToJson()
    {
        var extra = JsonNode.Parse(GetBody("""{"name":"a b","port":8080}""", "", "Json")!)!["Extra"]!;
        Assert.That(extra["name"]!.ToString(), Is.EqualTo("a b"));
        Assert.That(extra["port"]!.ToString(), Is.EqualTo("8080"));
    }

    /// <summary>
    /// A mistake in the parameters of the report does not stop the backup
    /// </summary>
    [TestCase("""{"port":8080}""")]
    [TestCase("{port:8080}")]
    public async Task BackupRunsWithAnyParameters(string extra)
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "file"), "content");
        var options = new Dictionary<string, string?>(TestOptions)
        {
            ["send-http-url"] = "http://127.0.0.1:9/",
            ["send-http-level"] = "Fatal",
            ["send-http-extra-parameters"] = extra
        };

        using var controller = new Controller("file://" + TARGETFOLDER, options, null);
        var result = await controller.BackupAsync([DATAFOLDER]);
        Assert.That(result.Errors, Is.Empty);
        Assert.That(result.Warnings.Count(), Is.EqualTo(extra.Contains('"') ? 0 : 1), string.Join("\n", result.Warnings));
    }
}
