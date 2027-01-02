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
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The recovery tool can restore from the remote storage with an index, and downloads
    /// the block files as the restored files need them (#5242)
    /// </summary>
    [TestFixture]
    [Category("RecoveryTool")]
    public class RecoveryToolRemoteRestoreTests : BasicSetupHelper
    {
        private string originalCurrentDirectory;

        [SetUp]
        public void SetUp()
        {
            this.originalCurrentDirectory = Directory.GetCurrentDirectory();
        }

        [TearDown]
        public void TearDown()
        {
            if (this.originalCurrentDirectory != null)
                Directory.SetCurrentDirectory(this.originalCurrentDirectory);
        }

        private string BackendUrl => "file://" + this.TARGETFOLDER;
        private string IndexFile => Path.Combine(this.RESTOREFOLDER, "index.txt");
        private string RestoreFolder => Path.Combine(this.RESTOREFOLDER, "restored");

        /// <summary>
        /// Makes two backups that give several block files, builds the index from the remote storage, and returns the options used
        /// </summary>
        private async Task<Dictionary<string, string>> MakeBackupsAndIndexAsync(bool encrypted)
        {
            var options = new Dictionary<string, string>(this.TestOptions)
            {
                ["no-encryption"] = (!encrypted).ToString(),
                ["blocksize"] = "10kb",
                ["dblock-size"] = "100kb"
            };

            // A file of a single block, which is in a single block file
            File.WriteAllText(Path.Combine(this.DATAFOLDER, "0-small.bin"), "small");

            for (var round = 0; round < 2; round++)
            {
                for (var i = 0; i < 6; i++)
                {
                    var data = new byte[60 * 1024];
                    new Random(round * 100 + i).NextBytes(data);
                    File.WriteAllBytes(Path.Combine(this.DATAFOLDER, $"{round}-{i}.bin"), data);
                }

                using (var c = new Controller(this.BackendUrl, options, null))
                    TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));

                // The versions are told apart by their time, which has a resolution of a second
                await Task.Delay(1100);
            }

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--passphrase={options["passphrase"]}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            return options;
        }

        /// <summary>
        /// Runs the recovery tool and returns the exit code and what it wrote
        /// </summary>
        private static (int ExitCode, string Output) Run(params string[] args)
        {
            var original = Console.Out;
            using var output = new StringWriter();
            Console.SetOut(output);
            try
            {
                return (CommandLine.RecoveryTool.Program.Main(args), output.ToString());
            }
            finally
            {
                Console.SetOut(original);
            }
        }

        /// <summary>
        /// Reads how many times a block file was downloaded, and how many block files there are, from the output of a restore
        /// </summary>
        private static (int Downloads, int BlockFiles) ReadDownloads(string output)
        {
            var m = Regex.Match(output, @"Downloaded (\d+) times from the (\d+) block files");
            Assert.That(m.Success, Is.True, output);
            return (int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value));
        }

        private void AssertRestored(IEnumerable<string> names)
        {
            var expected = names.OrderBy(x => x).ToArray();
            Assert.That(Directory.GetFiles(this.RestoreFolder).Select(Path.GetFileName).OrderBy(x => x).ToArray(), Is.EqualTo(expected));
            foreach (var name in expected)
                Assert.That(File.ReadAllBytes(Path.Combine(this.RestoreFolder, name)), Is.EqualTo(File.ReadAllBytes(Path.Combine(this.DATAFOLDER, name))), name);
        }

        private string[] SourceNames => Directory.GetFiles(this.DATAFOLDER).Select(Path.GetFileName).ToArray();

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public async Task AllFilesAreRestoredFromTheRemoteStorageAsync(bool encrypted)
        {
            var options = await MakeBackupsAndIndexAsync(encrypted);
            var tempFolders = Directory.GetDirectories(Library.Utility.TempFolder.SystemTempPath).Length;

            var (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}", $"--passphrase={options["passphrase"]}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            AssertRestored(this.SourceNames);

            var (downloads, blockFiles) = ReadDownloads(output);
            Assert.That(downloads, Is.EqualTo(blockFiles), "Each block file is downloaded once when all of them fit in the cache");
            Assert.That(Directory.GetCurrentDirectory(), Is.EqualTo(this.originalCurrentDirectory));
            Assert.That(Directory.GetDirectories(Library.Utility.TempFolder.SystemTempPath).Length, Is.EqualTo(tempFolders), "The downloaded files are removed");
        }

        [Test]
        public async Task AFilterDownloadsOnlyTheBlockFilesOfTheMatchingFilesAsync()
        {
            await MakeBackupsAndIndexAsync(false);

            var (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}", "--include=*0-small.bin");
            Assert.That(exitCode, Is.EqualTo(0), output);
            AssertRestored(["0-small.bin"]);

            var (downloads, blockFiles) = ReadDownloads(output);
            Assert.That(downloads, Is.EqualTo(1), output);
            Assert.That(blockFiles, Is.GreaterThan(2));
        }

        [Test]
        public async Task AVersionIsSelectedByItsNumberAsync()
        {
            await MakeBackupsAndIndexAsync(false);

            var (exitCode, output) = Run("restore", this.BackendUrl, "1", $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            AssertRestored(this.SourceNames.Where(x => x.StartsWith("0-", StringComparison.Ordinal)));
        }

        [Test]
        public async Task ABlockFileThatWasClosedIsDownloadedAgainAsync()
        {
            await MakeBackupsAndIndexAsync(false);

            var (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}", "--max-open-archives=1");
            Assert.That(exitCode, Is.EqualTo(0), output);
            AssertRestored(this.SourceNames);

            var (downloads, blockFiles) = ReadDownloads(output);
            Assert.That(downloads, Is.GreaterThanOrEqualTo(blockFiles));
        }

        [Test]
        public async Task ABlockFileThatIsGoneFailsOnlyTheFilesThatNeedItAsync()
        {
            await MakeBackupsAndIndexAsync(false);

            // The index still names the file
            var lost = File.ReadAllLines(this.IndexFile).Select(x => x.Split(", ")[1]).GroupBy(x => x).OrderByDescending(x => x.Count()).First().Key;
            File.Delete(Path.Combine(this.TARGETFOLDER, lost));

            var (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}");
            Assert.That(exitCode, Is.Not.EqualTo(0), output);
            Assert.That(output, Does.Contain($"The index names {lost}, which is not on the remote storage"));

            var intact = Directory.GetFiles(this.RestoreFolder)
                .Where(x => File.Exists(Path.Combine(this.DATAFOLDER, Path.GetFileName(x))))
                .Count(x => File.ReadAllBytes(x).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(this.DATAFOLDER, Path.GetFileName(x)))));
            Assert.That(intact, Is.InRange(1, this.SourceNames.Length - 1));
        }

        [Test]
        public async Task TheRestoreNeedsTheIndexAndThePassphraseAsync()
        {
            var options = await MakeBackupsAndIndexAsync(true);

            var (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}", $"--targetpath={this.RestoreFolder}");
            Assert.That(exitCode, Is.EqualTo(100), output);
            Assert.That(output, Does.Contain("--passphrase"));

            (exitCode, output) = Run("restore", this.BackendUrl, $"--indexfile={this.IndexFile}.missing", $"--targetpath={this.RestoreFolder}", $"--passphrase={options["passphrase"]}");
            Assert.That(exitCode, Is.EqualTo(100), output);
            Assert.That(output, Does.Contain("Index file not found"));
            Assert.That(Directory.Exists(this.RestoreFolder), Is.False);
        }
    }
}
