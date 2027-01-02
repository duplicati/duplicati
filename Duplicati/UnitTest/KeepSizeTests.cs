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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation;
using NUnit.Framework;
using NUnit.Framework.Legacy;

namespace Duplicati.UnitTest
{
    public class KeepSizeTests : BasicSetupHelper
    {
        private sealed record Fileset(long Version, int IsFullBackup, DateTime Time, long FileCount, long FileSizes, string? Label) : IListResultFileset;

        private static readonly DateTime Start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static Fileset[] Versions(int count)
            => Enumerable.Range(0, count)
                .Select(i => new Fileset(count - 1 - i, BackupType.FULL_BACKUP, Start.AddDays(i).ToLocalTime(), 0, 0, null))
                .ToArray();

        private static LocalDeleteDatabase.KeptSizeEstimate Estimate(IEnumerable<Fileset> versions, Func<int, long> dataOfVersion, long filelistSize, long blockVolumes = 0, long indexVolumes = 0)
            => new(
                versions.Select((x, i) => (x.Time.ToUniversalTime(), dataOfVersion(i))).ToDictionary(x => x.Item1, x => x.Item2),
                versions.ToDictionary(x => x.Time.ToUniversalTime(), x => filelistSize),
                blockVolumes,
                indexVolumes);

        [Test]
        [Category("Delete")]
        public void TheOldestVersionsAreDeletedUntilTheRestFit()
        {
            // Oldest first, each with 100 bytes only it uses and a 10 byte filelist
            var versions = Versions(4);
            var toDelete = KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, _ => 100, 10), 230).ToArray();

            CollectionAssert.AreEquivalent(versions.Take(2), toDelete);
        }

        [Test]
        [Category("Delete")]
        public void DataUsedByANewerVersionIsNotCountedAsFreed()
        {
            // The newest version still uses most of the data of the older ones
            var versions = Versions(4);
            var toDelete = KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, i => i == 3 ? 1000 : 5, 10), 1100).ToArray();

            CollectionAssert.IsEmpty(toDelete);
        }

        [Test]
        [Category("Delete")]
        public void IndexVolumesShrinkWithTheData()
        {
            // The index volumes are a tenth of the block volumes, so each version takes 110 + 10
            var versions = Versions(3);
            var estimate = Estimate(versions, _ => 100, 10, blockVolumes: 300, indexVolumes: 30);

            CollectionAssert.AreEquivalent(versions.Take(1), KeepSizeRemover.GetFilesetsToDelete(versions, estimate, 240).ToArray());
            CollectionAssert.AreEquivalent(versions.Take(2), KeepSizeRemover.GetFilesetsToDelete(versions, estimate, 239).ToArray());
        }

        private static List<Library.Logging.LogEntry> WarningsOf(Action action)
        {
            var messages = new List<Library.Logging.LogEntry>();
            using (Library.Logging.Log.StartIsolatingScope(true))
            using (Library.Logging.Log.StartScope(messages.Add))
                action();
            return messages.Where(x => x.Level == Library.Logging.LogMessageType.Warning).ToList();
        }

        [Test]
        [Category("Delete")]
        public void ANewestVersionCloseToTheLimitWarns()
        {
            // The newest version takes 110, which leaves 5 under the limit: less than 10% of 110
            var versions = Versions(3);
            var warnings = WarningsOf(() => KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, _ => 100, 10), 115, 10).ToArray());

            Assert.That(warnings.Select(x => x.Id), Is.EqualTo(new[] { "NewestVersionNearSizeLimit" }));
        }

        [Test]
        [Category("Delete")]
        public void ANewestVersionWithRoomUnderTheLimitDoesNotWarn()
        {
            // The newest version takes 110, which leaves 11 under the limit: 10% of 110
            var versions = Versions(3);
            var warnings = WarningsOf(() => KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, _ => 100, 10), 121, 10).ToArray());

            Assert.That(warnings, Is.Empty);
        }

        [Test]
        [Category("Delete")]
        public void ANewestVersionOverTheLimitOnlyWarnsThatItIsOver()
        {
            var versions = Versions(3);
            var warnings = WarningsOf(() => KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, _ => 100, 10), 50, 10).ToArray());

            Assert.That(warnings.Select(x => x.Id), Is.EqualTo(new[] { "NewestVersionOverSizeLimit" }));
        }

        [Test]
        [Category("Delete")]
        public void TheNewestVersionIsKeptOverTheLimit()
        {
            var versions = Versions(3);
            var toDelete = KeepSizeRemover.GetFilesetsToDelete(versions, Estimate(versions, _ => 100, 10), 50).ToArray();

            CollectionAssert.AreEquivalent(versions.Take(2), toDelete);
        }

        private const long FileSize = 1024 * 1024;

        [Test]
        [Category("Delete")]
        public void TheVolumesThatFreeTheMostAreCompactedUntilTheRestFit()
        {
            // Name, data, unused data, size; compacting frees the unused share of the size
            var volumes = new[]
            {
                ("a", 100L, 10L, 100L),
                ("b", 100L, 50L, 100L),
                ("c", 100L, 0L, 100L),
                ("d", 100L, 30L, 100L),
            };

            CollectionAssert.AreEqual(new[] { "b" }, LocalDeleteDatabase.SelectVolumesToFitSize(volumes, 400, 360).ToArray());
            CollectionAssert.AreEqual(new[] { "b", "d" }, LocalDeleteDatabase.SelectVolumesToFitSize(volumes, 400, 340).ToArray());
            CollectionAssert.AreEqual(new[] { "b", "d", "a" }, LocalDeleteDatabase.SelectVolumesToFitSize(volumes, 400, 100).ToArray(), "A volume without unused data frees nothing");
            CollectionAssert.IsEmpty(LocalDeleteDatabase.SelectVolumesToFitSize(volumes, 400, 400), "Nothing is compacted when the volumes fit");
            CollectionAssert.IsEmpty(LocalDeleteDatabase.SelectVolumesToFitSize(volumes, 400, 0), "Nothing is compacted without a limit");
        }

        [Test]
        [Category("Delete")]
        public void TheBlockVolumeTargetLeavesRoomForIndexesAndFilelists()
        {
            // The index volumes are a tenth of the block volumes, and each version has a 10 byte filelist
            var versions = Versions(3);
            var estimate = Estimate(versions, _ => 100, 10, blockVolumes: 300, indexVolumes: 30);
            var left = versions.Skip(1).Select(x => x.Time.ToUniversalTime());

            Assert.That(KeepSizeRemover.GetBlockVolumeSizeTarget(estimate, left, 240), Is.EqualTo(199), "(240 - 2 * 10) / 1.1, rounded down so the limit is not passed");
            Assert.That(KeepSizeRemover.GetBlockVolumeSizeTarget(estimate, left, 15), Is.EqualTo(1), "A limit below the filelists still compacts what it can");
        }

        private Dictionary<string, string?> Options(string? keepSize = null)
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["no-encryption"] = "true" };
            if (keepSize != null)
                options["keep-size"] = keepSize;
            return options;
        }

        private async Task BackUpAsync(int seed, Dictionary<string, string?> options, bool changeLargeFile = true, bool withSharedFile = false)
        {
            Directory.CreateDirectory(DATAFOLDER);
            if (withSharedFile)
            {
                // A file every later version keeps, so it shares a volume with data that is deleted
                var shared = new byte[FileSize];
                new Random(1000).NextBytes(shared);
                File.WriteAllBytes(Path.Combine(DATAFOLDER, "c.bin"), shared);
            }
            if (changeLargeFile)
            {
                var data = new byte[FileSize];
                new Random(seed).NextBytes(data);
                File.WriteAllBytes(Path.Combine(DATAFOLDER, "a.bin"), data);
            }

            // A small change in every version, so each backup is stored
            File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), $"version {seed}");

            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));
        }

        private async Task<int> CountVersionsAsync()
        {
            using var c = new Controller("file://" + TARGETFOLDER, Options(), null);
            return (await c.ListAsync()).Filesets.Count();
        }

        [Test]
        [Category("Delete")]
        public async Task ABackupDeletesTheOldestVersionsOverTheSizeAsync()
        {
            // Each version holds a different file, so each takes a little over 1 MiB
            await BackUpAsync(1, Options());
            await BackUpAsync(2, Options());
            // Without a threshold, the compact removes the data of the deleted version at once
            var options = Options("2560KB");
            options["threshold"] = "0";
            await BackUpAsync(3, options);

            Assert.That(await CountVersionsAsync(), Is.EqualTo(2));

            // The volume of the deleted version is no longer used, so the compact removed it
            var destination = Directory.GetFiles(TARGETFOLDER).Sum(x => new FileInfo(x).Length);
            Assert.That(destination, Is.LessThanOrEqualTo((long)(2.5 * FileSize)));
            Assert.That(destination, Is.GreaterThan(2 * FileSize));
        }

        [Test]
        [Category("Delete")]
        public async Task VersionsThatShareTheirDataAreKeptAsync()
        {
            // The large file does not change, so deleting old versions would free only their filelists
            await BackUpAsync(1, Options());
            await BackUpAsync(2, Options(), changeLargeFile: false);
            await BackUpAsync(3, Options("1536KB"), changeLargeFile: false);

            Assert.That(await CountVersionsAsync(), Is.EqualTo(3));
        }
    
        [Test]
        [Category("Delete")]
        public async Task TheSpaceOfDeletedVersionsIsFreedToTheSizeAsync()
        {
            // The first version stores a.bin and c.bin in one volume. Deleting it leaves that volume
            // half unused, which the default threshold does not compact on its own, as it needs two
            // volumes with unused data
            await BackUpAsync(1, Options(), withSharedFile: true);
            await BackUpAsync(2, Options());
            await BackUpAsync(3, Options("3584KB"));

            Assert.That(await CountVersionsAsync(), Is.EqualTo(2));

            var destination = Directory.GetFiles(TARGETFOLDER).Sum(x => new FileInfo(x).Length);
            Assert.That(destination, Is.LessThanOrEqualTo((long)(3.5 * FileSize)), "The unused data of the deleted version should be compacted away");
        }

        [Test]
        [Category("Delete")]
        public async Task ABackupWarnsWhenTheNewestVersionAlmostFillsTheSizeAsync()
        {
            // The newest version takes a little over 1 MiB, which leaves less than the default 10% under the limit
            await BackUpAsync(1, Options());
            await BackUpAsync(2, Options());
            File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "version 3");

            using var c = new Controller("file://" + TARGETFOLDER, Options("1100KB"), null);
            var results = await c.BackupAsync([DATAFOLDER]);

            Assert.That(results.Errors, Is.Empty);
            Assert.That(results.Warnings.Where(x => x.Contains("close to the limit")).Count(), Is.EqualTo(1), string.Join(Environment.NewLine, results.Warnings));
        }
    }
}
