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
using System.Net.Http;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// <c>duplicati-server-util run --wait</c> takes its exit code from the task of the run and from
/// the log. This reads both from a running server, with the connection the tool uses.
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task ServerUtilSeesTheFailureOfARunWithoutALog_Async()
    {
        await WithAuthenticatedServerAsync(async httpClient =>
        {
            // The first run cannot start when it cannot open its log file, and has no local database to write a log to
            var logFolder = Path.Combine(BASEFOLDER, "serverutil-run-logs");

            var backupId = await CreateBackupAsync(httpClient, "integration-passphrase", backupName: "ServerUtil run",
                extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "--log-file", Value = Path.Combine(logFolder, "backup.log") }]).ConfigureAwait(false);

            using var toolClient = new HttpClient { BaseAddress = new Uri(httpClient.BaseAddress!, "/api/v1/") };
            toolClient.DefaultRequestHeaders.Authorization = httpClient.DefaultRequestHeaders.Authorization;
            var connection = new CommandLine.ServerUtil.Connection(toolClient);

            // A file in the place of the folder
            await File.WriteAllTextAsync(logFolder, "").ConfigureAwait(false);
            var taskId = await connection.RunBackupAsync(backupId, false).ConfigureAwait(false);
            await connection.WaitForBackupAsync(backupId, TimeSpan.FromMilliseconds(200), _ => { }).ConfigureAwait(false);

            var state = await connection.GetTaskStateAsync(taskId!.Value).ConfigureAwait(false);
            var log = await connection.GetBackupStatusAsync(backupId).ConfigureAwait(false);
            Assert.That(state?.Status, Is.EqualTo("Failed"));
            Assert.That(state!.ErrorMessage, Does.Contain("serverutil-run-logs"));
            Assert.That(log, Is.EqualTo("No log generated"));
            Assert.That(await connection.GetTaskStateAsync(1000000).ConfigureAwait(false), Is.Null, "A task that the server does not know");
        }).ConfigureAwait(false);
    }
}
