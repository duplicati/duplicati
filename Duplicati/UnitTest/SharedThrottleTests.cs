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
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.StreamUtil;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that operations given the same limits share them
/// </summary>
[TestFixture]
[Category("Targeted")]
public class SharedThrottleTests : BasicSetupHelper
{
    /// <summary>
    /// Runs two backups at once, each with its own source, destination and database
    /// </summary>
    /// <param name="share">Gives a controller the shared limits</param>
    /// <returns>How long the backups took</returns>
    private async Task<TimeSpan> RunTwoBackupsAsync(Action<Controller> share)
    {
        var dbs = new List<string>();
        try
        {
            var backups = new List<Func<Task>>();
            foreach (var name in new[] { "a", "b" })
            {
                var source = Path.Combine(DATAFOLDER, name);
                var target = Path.Combine(TARGETFOLDER, name);
                Directory.CreateDirectory(source);
                Directory.CreateDirectory(target);
                var data = new byte[400 * 1024];
                new Random(name[0]).NextBytes(data);
                File.WriteAllBytes(Path.Combine(source, "data.bin"), data);

                var db = Path.Combine(BASEFOLDER, $"shared-throttle-{name}.sqlite");
                dbs.Add(db);
                var options = new Dictionary<string, string?>(TestOptions)
                {
                    ["dbpath"] = db,
                    ["log-file"] = Path.ChangeExtension(db, ".log"),
                    ["no-encryption"] = "true",
                };
                backups.Add(async () =>
                {
                    using var c = new Controller("file://" + target, options, null);
                    share(c);
                    TestUtils.AssertResults(await c.BackupAsync([source]));
                });
            }

            var watch = Stopwatch.StartNew();
            await Task.WhenAll(backups.ConvertAll(x => Task.Run(x)));
            return watch.Elapsed;
        }
        finally
        {
            foreach (var db in dbs)
                foreach (var file in new[] { db, Path.ChangeExtension(db, ".log") })
                    if (File.Exists(file))
                        File.Delete(file);
        }
    }

    [Test]
    public async Task TwoBackupsShareOneUploadLimitAsync()
    {
        var upload = new ThrottleManager { Limit = 100 * 1024 };
        var download = new ThrottleManager();

        var elapsed = await RunTwoBackupsAsync(c => c.ShareThrottle(upload, download));

        TestContext.Progress.WriteLine($"Two backups with a shared limit took {elapsed}");
        // 800 KB of random data takes about eight seconds at 100 KB/s, and four if each backup
        // had all of the limit
        Assert.That(elapsed, Is.GreaterThan(TimeSpan.FromSeconds(6)), "the backups did not share the limit");
    }

    [Test]
    public async Task TheJobLimitStillAppliesWithASharedLimitAsync()
    {
        var upload = new ThrottleManager();
        var download = new ThrottleManager();

        var elapsed = await RunTwoBackupsAsync(c =>
        {
            c.ShareThrottle(upload, download);
            c.SetThrottleSpeedsAsync(50 * 1024, 0).GetAwaiter().GetResult();
        });

        TestContext.Progress.WriteLine($"Two backups with their own limits and no shared limit took {elapsed}");
        // Each backup sends 400 KB at its own 50 KB/s, about eight seconds
        Assert.That(elapsed, Is.GreaterThan(TimeSpan.FromSeconds(6)), "the job's own limit was not applied");
    }
}
