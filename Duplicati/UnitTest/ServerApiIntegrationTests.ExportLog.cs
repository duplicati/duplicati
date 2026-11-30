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
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.CommandLine.ServerUtil.Commands;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The export-log command of ServerUtil reads the job and remote logs of a backup from a running
    /// server, and the stored log of the server
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task TheLogsOfABackupAreExportedFromTheServer_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "sample.txt"), "Export log sample");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            using var apiClient = new HttpClient { BaseAddress = new Uri(httpClient.BaseAddress!, "api/v1/") };
            apiClient.DefaultRequestHeaders.Authorization = httpClient.DefaultRequestHeaders.Authorization;
            var connection = new Duplicati.CommandLine.ServerUtil.Connection(apiClient);
            var warnings = new List<string>();

            var jobLog = await ExportLog.ReadAllAsync(connection, ExportLog.LogKind.Job, backupId, warnings.Add, CancellationToken.None).ConfigureAwait(false);
            var results = jobLog.Where(x => x.GetProperty("Type").GetString() == "Result").ToList();
            Assert.That(results, Has.Count.EqualTo(2), "Both runs should be in the job log");
            Assert.That(results[0].GetProperty("ID").GetInt64(), Is.GreaterThan(results[1].GetProperty("ID").GetInt64()), "The newest run should come first");

            var remoteLog = await ExportLog.ReadAllAsync(connection, ExportLog.LogKind.Remote, backupId, warnings.Add, CancellationToken.None).ConfigureAwait(false);
            Assert.That(remoteLog.Select(x => x.GetProperty("Operation").GetString()), Does.Contain("put"), "The uploads should be in the remote log");
            Assert.That(remoteLog.Select(x => x.GetProperty("ID").GetInt64()), Is.Ordered.Descending);

            // The server may have stored nothing, so only reading it is checked
            var storedLog = await ExportLog.ReadAllAsync(connection, ExportLog.LogKind.Stored, null, warnings.Add, CancellationToken.None).ConfigureAwait(false);
            Assert.That(storedLog, Is.Not.Null);
            Assert.That(warnings, Is.Empty);
        }).ConfigureAwait(false);
    }
}
