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
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The recovery tool can build its index from the index files on the remote storage, so the
    /// block files do not have to be downloaded first (#5242). The index has to be the one that
    /// downloading everything gives, also when the index files are lost or describe a file that is gone.
    /// </summary>
    [TestFixture]
    [Category("RecoveryTool")]
    public class RecoveryToolRemoteIndexTests : BasicSetupHelper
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
            // The recovery tool changes the current directory
            if (this.originalCurrentDirectory != null)
                Directory.SetCurrentDirectory(this.originalCurrentDirectory);
        }

        private string BackendUrl => "file://" + this.TARGETFOLDER;
        private string DownloadFolder => Path.Combine(this.RESTOREFOLDER, "downloaded");
        private string RemoteIndexFile => Path.Combine(this.RESTOREFOLDER, "remote-index.txt");

        /// <summary>
        /// Makes two backups that give several block files, and returns the options used
        /// </summary>
        private async Task<Dictionary<string, string>> MakeBackupsAsync(bool encrypted)
        {
            var options = new Dictionary<string, string>(this.TestOptions)
            {
                ["no-encryption"] = (!encrypted).ToString(),
                ["blocksize"] = "10kb",
                ["dblock-size"] = "100kb"
            };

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
            }

            Assert.That(Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").Length, Is.GreaterThan(2));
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
        /// Downloads everything and builds the index from it, and returns the lines of that index
        /// </summary>
        private string[] BuildLocalIndex(string passphrase)
        {
            Assert.That(Run("download", this.BackendUrl, this.DownloadFolder, $"--passphrase={passphrase}").ExitCode, Is.EqualTo(0));
            Assert.That(Run("index", this.DownloadFolder).ExitCode, Is.EqualTo(0));
            // The index of the downloaded files also lists the manifest of each block file, which is not a block
            return File.ReadAllLines(Path.Combine(this.DownloadFolder, "index.txt")).Where(x => !x.StartsWith("manifest, ", StringComparison.Ordinal)).ToArray();
        }

        [Test]
        [TestCase(false)]
        [TestCase(true)]
        public async Task TheIndexFromTheRemoteStorageIsTheIndexOfTheDownloadedFilesAsync(bool encrypted)
        {
            var options = await MakeBackupsAsync(encrypted);

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.RemoteIndexFile}", $"--passphrase={options["passphrase"]}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            Assert.That(output, Does.Not.Contain("downloading"), "No block file is downloaded when the index files describe them all");

            var local = BuildLocalIndex(options["passphrase"]);
            Assert.That(local, Is.Not.Empty);
            Assert.That(File.ReadAllLines(this.RemoteIndexFile), Is.EquivalentTo(local));

            // The restore reads the index that was made from the remote storage
            var restoreFolder = Path.Combine(this.RESTOREFOLDER, "restored");
            Assert.That(Run("restore", this.DownloadFolder, $"--targetpath={restoreFolder}", $"--indexfile={this.RemoteIndexFile}").ExitCode, Is.EqualTo(0));
            foreach (var file in Directory.GetFiles(this.DATAFOLDER))
                Assert.That(File.ReadAllBytes(Path.Combine(restoreFolder, Path.GetFileName(file))), Is.EqualTo(File.ReadAllBytes(file)), file);
        }

        [Test]
        [TestCase(false, false)]
        [TestCase(true, false)]
        [TestCase(false, true)]
        public async Task ABlockFileThatNoIndexFileDescribesIsReadItselfAsync(bool encrypted, bool loseAll)
        {
            var options = await MakeBackupsAsync(encrypted);
            var indexFiles = Directory.GetFiles(this.TARGETFOLDER, "*.dindex.*");
            foreach (var file in loseAll ? indexFiles : indexFiles.Take(1))
                File.Delete(file);

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.RemoteIndexFile}", $"--passphrase={options["passphrase"]}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            Assert.That(output, Does.Contain("not described by an index file"));

            Assert.That(File.ReadAllLines(this.RemoteIndexFile), Is.EquivalentTo(BuildLocalIndex(options["passphrase"])));
        }

        [Test]
        public async Task AnIndexFileThatDescribesAMissingBlockFileIsReportedAsync()
        {
            var options = await MakeBackupsAsync(false);
            var lost = Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").First();
            File.Delete(lost);

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.RemoteIndexFile}");
            Assert.That(exitCode, Is.EqualTo(0), output);
            Assert.That(output, Does.Contain($"WARNING: An index file describes {Path.GetFileName(lost)}, which is not on the remote storage"));

            // What is left is what downloading the files that are left gives
            var remote = File.ReadAllLines(this.RemoteIndexFile);
            Assert.That(remote, Has.None.Contains(Path.GetFileName(lost)));
            Assert.That(remote, Is.EquivalentTo(BuildLocalIndex(options["passphrase"])));
        }

        [Test]
        public async Task EncryptedFilesAreNotIndexedWithoutAPassphraseAsync()
        {
            await MakeBackupsAsync(true);

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.RemoteIndexFile}");
            Assert.That(exitCode, Is.EqualTo(100), output);
            Assert.That(output, Does.Contain("--passphrase"));
            Assert.That(File.Exists(this.RemoteIndexFile), Is.False);
        }

        [Test]
        public async Task ADamagedIndexFileIsAnErrorAndItsBlockFilesAreReadAsync()
        {
            var options = await MakeBackupsAsync(false);
            var damaged = Directory.GetFiles(this.TARGETFOLDER, "*.dindex.*").First();
            File.WriteAllBytes(damaged, new byte[200]);

            var (exitCode, output) = Run("index", this.BackendUrl, $"--indexfile={this.RemoteIndexFile}");
            Assert.That(exitCode, Is.EqualTo(200), output);
            Assert.That(File.ReadAllLines(this.RemoteIndexFile), Is.EquivalentTo(BuildLocalIndex(options["passphrase"])));
        }
    }
}
