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
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Docker.DotNet;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Runs a backup that reports to Prometheus in both ways the module offers, and checks that a real
/// Prometheus reads the metrics: through a Pushgateway, and through the textfile collector of the node
/// exporter. The text format is also checked with promtool. The tests need Docker with Linux containers,
/// and are skipped without it. CI runs them in the Prometheus job of the backend tests workflow.
/// </summary>
[Category("PrometheusContainer")]
public class PrometheusReportContainerTests : BasicSetupHelper
{
    private const string PrometheusImage = "prom/prometheus:v3.15.1";
    private const string PushgatewayImage = "prom/pushgateway:v1.11.5";
    private const string NodeExporterImage = "prom/node-exporter:v1.12.1";

    private const string BackupName = "Docs / 2026";

    private const string PrometheusConfig = """
        global:
          scrape_interval: 1s
        scrape_configs:
          - job_name: pushgateway
            honor_labels: true
            static_configs:
              - targets: ['pushgateway:9091']
          - job_name: node
            static_configs:
              - targets: ['node:9100']
        """;

    private static async Task<bool> IsDockerAvailableAsync()
    {
        try
        {
            using var client = new DockerClientConfiguration().CreateClient();
            await client.System.PingAsync();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Asks Prometheus for the value of a query, waiting until it has one
    /// </summary>
    private static async Task<string?> QueryAsync(HttpClient client, string prometheusUrl, string query)
    {
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (DateTime.UtcNow < deadline)
        {
            var json = await client.GetStringAsync(prometheusUrl + "/api/v1/query?query=" + Uri.EscapeDataString(query));
            using var doc = JsonDocument.Parse(json);
            var result = doc.RootElement.GetProperty("data").GetProperty("result");
            if (result.GetArrayLength() > 0)
                return result[0].GetProperty("value")[1].GetString();
            await Task.Delay(1000);
        }

        return null;
    }

    [Test]
    public async Task PrometheusReadsTheMetricsOfABackupAsync()
    {
        if (!await IsDockerAvailableAsync())
            Assert.Ignore("Docker is not available");

        INetwork? network = null;
        IContainer? pushgateway = null, nodeExporter = null, prometheus = null;
        try
        {
            network = new NetworkBuilder().Build();

            pushgateway = new ContainerBuilder()
                .WithImage(PushgatewayImage)
                .WithNetwork(network)
                .WithNetworkAliases("pushgateway")
                .WithPortBinding(9091, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9091).ForPath("/-/ready")))
                .Build();

            nodeExporter = new ContainerBuilder()
                .WithImage(NodeExporterImage)
                .WithNetwork(network)
                .WithNetworkAliases("node")
                .WithCommand("--collector.disable-defaults", "--collector.textfile", "--collector.textfile.directory=/textfile")
                .WithPortBinding(9100, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9100).ForPath("/metrics")))
                .Build();

            prometheus = new ContainerBuilder()
                .WithImage(PrometheusImage)
                .WithNetwork(network)
                .WithResourceMapping(Encoding.UTF8.GetBytes(PrometheusConfig), "/etc/prometheus/prometheus.yml", UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead)
                .WithPortBinding(9090, true)
                .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(9090).ForPath("/-/ready")))
                .Build();

            try
            {
                await network.CreateAsync();
                await pushgateway.StartAsync();
                await nodeExporter.StartAsync();
                await prometheus.StartAsync();
            }
            catch (Exception ex) when (ex is DockerApiException || ex.InnerException is DockerApiException)
            {
                Assert.Ignore($"The containers could not start: {ex.Message}");
            }

            // A real backup reports in both ways
            // A folder of its own, emptied first, so a file from an earlier run is not read
            var metricsFolder = Path.Combine(BASEFOLDER, "prometheus-metrics");
            if (Directory.Exists(metricsFolder))
                Directory.Delete(metricsFolder, true);
            var textfile = Path.Combine(metricsFolder, "duplicati.prom");
            File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
            File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "some more data");

            var options = TestOptions;
            options["backup-name"] = BackupName;
            options["prometheus-textfile"] = textfile;
            options["prometheus-pushgateway-url"] = $"http://{pushgateway.Hostname}:{pushgateway.GetMappedPublicPort(9091)}";
            using (var c = new Controller("file://" + TARGETFOLDER, options, null))
                // A push the Pushgateway refuses, as for a format error, is a warning, and fails this
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

            var metrics = await File.ReadAllBytesAsync(textfile);

            // promtool reads the file as Prometheus does, and also lints it
            await prometheus.CopyAsync(metrics, "/tmp/duplicati.prom", UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead);
            var check = await prometheus.ExecAsync(["sh", "-c", "promtool check metrics < /tmp/duplicati.prom"]);
            Assert.That(check.ExitCode, Is.EqualTo(0), check.Stdout + check.Stderr);

            // The node exporter reads the file from its textfile folder
            await nodeExporter.CopyAsync(metrics, "/textfile/duplicati.prom", UnixFileModes.UserRead | UnixFileModes.GroupRead | UnixFileModes.OtherRead);

            using var client = new HttpClient();
            var prometheusUrl = $"http://{prometheus.Hostname}:{prometheus.GetMappedPublicPort(9090)}";

            // Through the Pushgateway, with the grouping labels of the push
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_last_run_result{{job=\"duplicati\",backup=\"{BackupName}\",operation=\"Backup\",result=\"success\"}}"), Is.EqualTo("1"));
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_last_run_result{{job=\"duplicati\",backup=\"{BackupName}\",result=\"error\"}}"), Is.EqualTo("0"));
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_backup_examined_files{{job=\"duplicati\",backup=\"{BackupName}\"}}"), Is.EqualTo("2"));
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_backend_versions{{job=\"duplicati\",backup=\"{BackupName}\"}}"), Is.EqualTo("1"));

            // Through the textfile collector of the node exporter
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_last_run_result{{job=\"node\",backup=\"{BackupName}\",result=\"success\"}}"), Is.EqualTo("1"));
            Assert.That(await QueryAsync(client, prometheusUrl, $"duplicati_backup_added_files{{job=\"node\",backup=\"{BackupName}\"}}"), Is.EqualTo("2"));

            // The textfile collector found no error in the file
            Assert.That(await QueryAsync(client, prometheusUrl, "node_textfile_scrape_error{job=\"node\"}"), Is.EqualTo("0"));
        }
        finally
        {
            foreach (var container in new[] { prometheus, nodeExporter, pushgateway })
                if (container != null)
                    await container.DisposeAsync();
            if (network != null)
                await network.DeleteAsync();
        }
    }
}
