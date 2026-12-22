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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Modules.Builtin;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The Prometheus report module writes the result of a run as metrics, to a file for the textfile
/// collector of the node exporter or to a Pushgateway (#3362). The tests with a real Prometheus are
/// in <see cref="PrometheusReportContainerTests"/>.
/// </summary>
public class PrometheusReportTests : BasicSetupHelper
{
    /// <summary>
    /// Records the requests instead of sending them
    /// </summary>
    private sealed class RecordingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        public readonly List<(HttpMethod Method, Uri Uri, string? ContentType, string? Authorization, string Body)> Requests = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add((request.Method, request.RequestUri!, request.Content?.Headers.ContentType?.ToString(), request.Headers.Authorization?.ToString(), body));
            return new HttpResponseMessage(status) { Content = new StringContent(status == HttpStatusCode.OK ? "" : "text format parsing error") };
        }
    }

    /// <summary>
    /// A finished run with a result, as the operations give it
    /// </summary>
    private sealed class FakeResult : IBasicResults
    {
        public DateTime BeginTime { get; init; } = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        public DateTime EndTime { get; init; } = new DateTime(2026, 12, 1, 10, 1, 30, DateTimeKind.Utc);
        public TimeSpan Duration => EndTime - BeginTime;
        public IEnumerable<string> Errors { get; init; } = [];
        public IEnumerable<string> Warnings { get; init; } = [];
        public IEnumerable<string> Messages { get; init; } = [];
        public ParsedResultType ParsedResult { get; init; } = ParsedResultType.Success;
        public bool Interrupted { get; init; }
    }

    private static PrometheusReport Configured(Dictionary<string, string?> options, HttpMessageHandler? handler = null)
    {
        var module = handler == null ? new PrometheusReport() : new PrometheusReport(handler);
        module.Configure(options);
        return module;
    }

    private static void Run(PrometheusReport module, string operation, IBasicResults? result, Exception? exception = null)
    {
        var url = "file:///tmp/target";
        string[]? paths = [];
        module.OnStart(operation, ref url, ref paths);
        module.OnFinish(result!, exception!);
    }

    [Test]
    public async Task ABackupWritesItsResultToTheTextfile()
    {
        // A folder of its own, emptied first, so a file from an earlier run is not read
        var metricsFolder = Path.Combine(BASEFOLDER, "prometheus-metrics");
        if (Directory.Exists(metricsFolder))
            Directory.Delete(metricsFolder, true);
        var textfile = Path.Combine(metricsFolder, "duplicati.prom");
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
        File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "some more data");

        var options = TestOptions;
        options["backup-name"] = "Documents";
        options["prometheus-textfile"] = textfile;
        using (var c = new Controller("file://" + TARGETFOLDER, options, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        var metrics = File.ReadAllText(textfile);
        Assert.That(metrics, Does.Contain("duplicati_last_run_result{backup=\"Documents\",operation=\"Backup\",result=\"success\"} 1\n"));
        Assert.That(metrics, Does.Contain("duplicati_last_run_result{backup=\"Documents\",operation=\"Backup\",result=\"error\"} 0\n"));
        Assert.That(metrics, Does.Contain("duplicati_backup_examined_files{backup=\"Documents\",operation=\"Backup\"} 2\n"));
        Assert.That(metrics, Does.Contain("duplicati_backup_added_files{backup=\"Documents\",operation=\"Backup\"} 2\n"));
        Assert.That(metrics, Does.Contain("duplicati_backend_versions{backup=\"Documents\",operation=\"Backup\"} 1\n"));
        Assert.That(metrics, Does.Match("duplicati_backend_uploaded_bytes\\{backup=\"Documents\",operation=\"Backup\"\\} [1-9][0-9]*\n"));

        // No file is left behind from writing it
        Assert.That(Directory.GetFiles(Path.GetDirectoryName(textfile)!), Is.EqualTo(new[] { textfile }));
    }

    [Test]
    public void TheMetricsArePushedToTheGroupOfTheBackupAndOperation()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var module = Configured(new()
        {
            ["backup-name"] = "Photos / 2026",
            ["prometheus-pushgateway-url"] = "http://user:p%40ss@pushgateway:9091/",
        }, handler);

        Run(module, "Backup", new FakeResult { ParsedResult = ParsedResultType.Warning, Warnings = ["w1", "w2"] });

        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        var request = handler.Requests[0];
        Assert.That(request.Method, Is.EqualTo(HttpMethod.Put));
        // Each value is one part of the path, also the name with a slash
        Assert.That(request.Uri.ToString(), Is.EqualTo("http://pushgateway:9091/metrics/job@base64/ZHVwbGljYXRp/backup@base64/UGhvdG9zIC8gMjAyNg==/operation@base64/QmFja3Vw"));
        Assert.That(request.ContentType, Does.StartWith("text/plain; version=0.0.4"));
        Assert.That(request.Authorization, Is.EqualTo("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("user:p@ss"))));
        Assert.That(request.Body, Does.Contain("duplicati_last_run_result{backup=\"Photos / 2026\",operation=\"Backup\",result=\"warning\"} 1\n"));
        Assert.That(request.Body, Does.Contain("duplicati_last_run_warnings{backup=\"Photos / 2026\",operation=\"Backup\"} 2\n"));
        Assert.That(request.Body, Does.Contain("duplicati_last_run_duration_seconds{backup=\"Photos / 2026\",operation=\"Backup\"} 90\n"));
        Assert.That(request.Body, Does.Contain("duplicati_last_run_end_timestamp_seconds{backup=\"Photos / 2026\",operation=\"Backup\"} 1796119290\n"));
    }

    [Test]
    public void OnlyTheChosenOperationsAreReported()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        var module = Configured(new() { ["prometheus-pushgateway-url"] = "http://pushgateway:9091" }, handler);
        Run(module, "Restore", new FakeResult());
        Assert.That(handler.Requests, Is.Empty, "a restore is not reported by default");

        module = Configured(new() { ["prometheus-pushgateway-url"] = "http://pushgateway:9091", ["prometheus-operations"] = "Backup,Restore" }, handler);
        Run(module, "Restore", new FakeResult());
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
        Assert.That(handler.Requests[0].Uri.ToString(), Does.EndWith("/operation@base64/UmVzdG9yZQ=="));
    }

    [Test]
    public void NothingIsReportedWithoutATarget()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK);
        Run(Configured(new(), handler), "Backup", new FakeResult());
        Assert.That(handler.Requests, Is.Empty);
    }

    [Test]
    public void ARunThatFailedIsReportedAsFatal()
    {
        var metrics = PrometheusReport.FormatMetrics("b", "Backup", null, new Exception("the destination is gone"), new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.That(metrics, Does.Contain("duplicati_last_run_result{backup=\"b\",operation=\"Backup\",result=\"fatal\"} 1\n"));
        Assert.That(metrics, Does.Contain("duplicati_last_run_result{backup=\"b\",operation=\"Backup\",result=\"success\"} 0\n"));
        Assert.That(metrics, Does.Contain("duplicati_last_run_errors{backup=\"b\",operation=\"Backup\"} 1\n"));
    }

    [Test]
    public void LabelValuesAreEscaped()
    {
        var metrics = PrometheusReport.FormatMetrics("a \"b\" c\\d\ne", "Backup", new FakeResult(), null, DateTime.UtcNow);
        Assert.That(metrics, Does.Contain("{backup=\"a \\\"b\\\" c\\\\d\\ne\",operation=\"Backup\"}"));
    }

    [Test]
    public void EveryMetricHasOneHelpAndTypeLine()
    {
        var metrics = PrometheusReport.FormatMetrics("b", "Backup", new FakeResult(), null, DateTime.UtcNow);
        var names = metrics.Split('\n').Where(x => x.Length > 0 && !x.StartsWith('#')).Select(x => x[..x.IndexOf('{')]).Distinct().ToList();
        foreach (var name in names)
        {
            Assert.That(metrics.Split('\n').Count(x => x == "# TYPE " + name + " gauge"), Is.EqualTo(1), name);
            Assert.That(metrics.Split('\n').Count(x => x.StartsWith("# HELP " + name + " ", StringComparison.Ordinal)), Is.EqualTo(1), name);
        }
        Assert.That(metrics, Does.EndWith("\n"));
    }

    [Test]
    public void APushThatFailsDoesNotFailTheRun()
    {
        var handler = new RecordingHandler(HttpStatusCode.BadRequest);
        var module = Configured(new() { ["prometheus-pushgateway-url"] = "http://pushgateway:9091" }, handler);

        Assert.That(() => Run(module, "Backup", new FakeResult()), Throws.Nothing);
        Assert.That(handler.Requests, Has.Count.EqualTo(1));
    }
}
