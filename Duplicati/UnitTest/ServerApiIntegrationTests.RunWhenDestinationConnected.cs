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
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Duplicati.Server;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A backup runs when the drive that holds its destination is connected (#6304)
/// </summary>
public partial class ServerApiIntegrationTests
{
    [Test]
    [Category("Integration")]
    public async Task ABackupRunsWhenItsDestinationFolderAppears_Async()
    {
        File.WriteAllText(Path.Combine(this.DATAFOLDER, "a.txt"), "a");
        var target = Path.Combine(BASEFOLDER, "removable-drive", "backup");

        var interval = Scheduler.DestinationCheckInterval;
        Scheduler.DestinationCheckInterval = TimeSpan.FromSeconds(1);
        try
        {
            await WithAuthenticatedServerAsync(async httpClient =>
            {
                async Task<bool> HasRunAsync(string id)
                    => (await AssertBackupListedAsync(httpClient, id).ConfigureAwait(false)).Metadata?.ContainsKey("LastBackupFinished") ?? false;

                var backupId = await CreateBackupAsync(httpClient, "integration-passphrase", targetFolder: target,
                    extraSettings: [new BackupAndScheduleInputDto.SettingInputDto { Name = "--" + Scheduler.RUN_WHEN_DESTINATION_CONNECTED_OPTION, Value = "true" }])
                    .ConfigureAwait(false);

                // The drive is not connected; the scheduler sees that before it is
                Directory.Delete(Path.GetDirectoryName(target)!, true);
                await Task.Delay(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                Assert.That(await HasRunAsync(backupId).ConfigureAwait(false), Is.False, "the backup does not run while its destination is missing");

                Directory.CreateDirectory(target);
                var stopwatch = Stopwatch.StartNew();
                while (!await HasRunAsync(backupId).ConfigureAwait(false))
                {
                    Assert.That(stopwatch.Elapsed, Is.LessThan(TimeSpan.FromMinutes(1)), "the backup should run once its destination is there");
                    await Task.Delay(250).ConfigureAwait(false);
                }

                Assert.That(Directory.GetFiles(target, "*.dlist.*"), Is.Not.Empty, "the backup wrote to the destination");
            }).ConfigureAwait(false);
        }
        finally
        {
            Scheduler.DestinationCheckInterval = interval;
        }
    }
}
