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
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The log of a backup is read together with the entries of the server log for that backup,
/// so an error that stopped a run before it wrote its own log is seen with the backup (#1152)
/// </summary>
public partial class ServerApiIntegrationTests
{
    private static async Task<CombinedLogOutputDto> GetCombinedLogAsync(HttpClient httpClient, string backupId)
    {
        var response = await httpClient.GetAsync($"/api/v1/backup/{backupId}/combined-log?pagesize=50").ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<CombinedLogOutputDto>(JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The combined log was empty");
    }

    /// <summary>
    /// Runs a backup that fails, and waits for it to finish
    /// </summary>
    private async Task RunFailingBackupAsync(HttpClient httpClient, string backupId)
    {
        var response = await httpClient.PostAsync($"/api/v1/backup/{backupId}/run", null).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Task response was empty");
        Assert.ThrowsAsync<InvalidOperationException>(() => WaitForTaskCompletionAsync(httpClient, task.ID), "the run should fail");
    }

    [Test]
    [Category("Integration")]
    public async Task TheCombinedLogHoldsTheBackupLogAndTheServerLogOfTheBackup_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "a.txt"), "a");

        // After the backups are saved, their destination folders are replaced with files, so a run fails
        var failingTarget = Path.Combine(BASEFOLDER, "failing-target");
        var otherTarget = Path.Combine(BASEFOLDER, "other-target");
        static void ReplaceWithFile(string folder)
        {
            Directory.Delete(folder, true);
            File.WriteAllText(folder, "");
        }
        // The fixture does not remove these, and other tests use the same names for their folders
        void RemoveTargets()
        {
            foreach (var target in new[] { failingTarget, otherTarget })
                if (File.Exists(target))
                    File.Delete(target);
                else if (Directory.Exists(target))
                    Directory.Delete(target, true);
        }

        RemoveTargets();
        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                Assert.That(await GetApiExtensionsAsync(httpClient).ConfigureAwait(false), Does.Contain(SystemInfoProvider.CombinedLogExtension));

                var good = await CreateBackupAsync(httpClient, "integration-passphrase", "good").ConfigureAwait(false);
                // No retries, so the failing runs end at once
                BackupAndScheduleInputDto.SettingInputDto[] noRetries = [new() { Name = "--number-of-retries", Value = "0" }];
                var failing = await CreateBackupAsync(httpClient, "integration-passphrase", "failing", targetFolder: failingTarget, extraSettings: noRetries).ConfigureAwait(false);
                var other = await CreateBackupAsync(httpClient, "integration-passphrase", "other failing", targetFolder: otherTarget, extraSettings: noRetries).ConfigureAwait(false);
                ReplaceWithFile(failingTarget);
                ReplaceWithFile(otherTarget);
                var neverRun = await CreateBackupAsync(httpClient, "integration-passphrase", "never run").ConfigureAwait(false);

                await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{good}/run").ConfigureAwait(false);
                await RunFailingBackupAsync(httpClient, failing).ConfigureAwait(false);
                await RunFailingBackupAsync(httpClient, other).ConfigureAwait(false);

                var goodLog = await GetCombinedLogAsync(httpClient, good).ConfigureAwait(false);
                Assert.That(goodLog.BackupLogAvailable, Is.True);
                Assert.That(goodLog.Entries.Where(x => x.Source == CombinedLog.BackupSource).Select(x => x.Type), Does.Contain("Result"),
                    "the result of the run is in the log of the backup");
                Assert.That(goodLog.Entries.Where(x => x.Source == CombinedLog.ServerSource), Is.Empty, "the run wrote nothing to the server log");

                var failingLog = await GetCombinedLogAsync(httpClient, failing).ConfigureAwait(false);
                var serverEntries = failingLog.Entries.Where(x => x.Source == CombinedLog.ServerSource).ToList();
                Assert.That(serverEntries, Is.Not.Empty, "the failed run is in the server log");
                var messages = string.Join(" | ", serverEntries.Select(x => x.Message));
                Assert.That(serverEntries.Select(x => x.Message), Has.Some.Contains("\"failing\""), "the failed run of this backup is listed: " + messages);
                Assert.That(serverEntries.Select(x => x.Message), Has.None.Contains("other failing"), "the server log of another backup is not listed: " + messages);
                Assert.That(failingLog.Entries.Select(x => x.Timestamp), Is.Ordered.Descending);

                var neverRunLog = await GetCombinedLogAsync(httpClient, neverRun).ConfigureAwait(false);
                Assert.That(neverRunLog.BackupLogAvailable, Is.False);
                Assert.That(neverRunLog.BackupLogUnavailableReason, Is.EqualTo("missing"), "a backup that never ran has no database");
                Assert.That(neverRunLog.Entries, Is.Empty);
            }).ConfigureAwait(false);
        }
        finally
        {
            RemoveTargets();
        }
    }
}
