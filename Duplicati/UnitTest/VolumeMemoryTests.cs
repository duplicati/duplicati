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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The volumes are compressed into temporary files, so the memory of a backup
    /// must not grow with the volume size times the number of compressors
    /// </summary>
    [TestFixture]
    public class VolumeMemoryTests : BasicSetupHelper
    {
        private const long MiB = 1024 * 1024;

        /// <summary>
        /// The size of each volume, and the number of volumes that are compressed at the same time
        /// </summary>
        private const int VolumeSizeMiB = 100;
        private const int Compressors = 4;

        /// <summary>
        /// Collects the garbage and returns the size of what is still in use
        /// </summary>
        private static long LiveMemory()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true);
            return GC.GetTotalMemory(false);
        }

        /// <summary>
        /// Runs a backup and returns the most memory that was in use during it, above what was in use before
        /// </summary>
        private async Task<long> PeakMemoryOfBackupAsync(Dictionary<string, string?> options)
        {
            var before = LiveMemory();
            var peak = before;
            using var done = new CancellationTokenSource();
            var sampler = Task.Run(async () =>
            {
                while (!done.IsCancellationRequested)
                {
                    peak = Math.Max(peak, LiveMemory());
                    await Task.Delay(100);
                }
            });

            try
            {
                using var c = new Controller("file://" + TARGETFOLDER, options, null);
                TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
            }
            finally
            {
                done.Cancel();
                await sampler;
            }

            return peak - before;
        }

        [Test]
        [Category("Targeted")]
        public async Task MemoryDoesNotGrowWithVolumeSizeAndCompressorsAsync()
        {
            // Random data is not compressed, so the volumes get their full size.
            // One file for each compressor, so all of them fill a volume at the same time.
            var rnd = new Random(42);
            var buffer = new byte[MiB];
            for (var i = 0; i < Compressors; i++)
            {
                using var fs = File.Create(Path.Combine(DATAFOLDER, $"file{i}.bin"));
                for (var n = 0; n < VolumeSizeMiB; n++)
                {
                    rnd.NextBytes(buffer);
                    fs.Write(buffer);
                }
            }

            var options = new Dictionary<string, string?>(TestOptions)
            {
                ["blocksize"] = "1mb",
                ["dblock-size"] = $"{VolumeSizeMiB}mb",
                ["concurrency-compressors"] = Compressors.ToString(),
                ["log-file-log-level"] = nameof(Library.Logging.LogMessageType.Warning)
            };

            var peak = await PeakMemoryOfBackupAsync(options);

            var volumes = Directory.GetFiles(TARGETFOLDER, "*.dblock.*").Select(x => new FileInfo(x).Length).ToList();
            TestContext.Progress.WriteLine($"Peak memory of the backup: {peak / MiB} MiB, volumes: {string.Join(", ", volumes.Select(x => x / MiB))} MiB");

            // The check is only worth something if large volumes were made
            Assert.That(volumes.Count(x => x > VolumeSizeMiB * MiB / 2), Is.GreaterThanOrEqualTo(Compressors - 1), "The backup should make large volumes");

            // Holding the volumes in memory takes 400 MiB, and holding one of them takes 100 MiB
            Assert.That(peak, Is.LessThan(VolumeSizeMiB * MiB * 3 / 4), "The memory of the backup should stay under the size of one volume");
        }
    }
}
