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
using Duplicati.Library.Main.Database;
using Duplicati.Library.Utility;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    [TestFixture]
    public class RecoveryToolTests : BasicSetupHelper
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
            // Since the RecoveryTool changes the current directory, we will reset it so that
            // the teardown methods do not complain about the paths being used by another process.
            if (this.originalCurrentDirectory != null)
            {
                Directory.SetCurrentDirectory(this.originalCurrentDirectory);
            }
        }

        [Test]
        [Category("RecoveryTool")]
        public void RecoveryRestorePrefix()
        {
            string sourceDirsep;
            long fileCount;
            string largestprefix;
            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] { }, out sourceDirsep, out fileCount);
            Assert.AreEqual("", largestprefix);
            // sourceDirsep unspecified
            Assert.AreEqual(0, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] { "" }, out sourceDirsep, out fileCount);
            Assert.AreEqual("", largestprefix);
            // sourceDirsep unspecified
            Assert.AreEqual(1, fileCount);

            // Windows paths
            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("C:\\Users\\User\\Pictures\\", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(1, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png",
                "C:\\Users\\User\\Pictures\\b.jpg",
                "C:\\Users\\User\\Pictures\\c.txt"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("C:\\Users\\User\\Pictures\\", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(3, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png",
                "C:\\Users\\User\\Pictures\\b.jpg",
                "C:\\Users\\User2\\Pictures\\b.jpg"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("C:\\Users\\", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(3, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png",
                "C:\\Users\\User\\Pictures\\b.jpg",
                "C:\\Data\\a.png"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("C:\\", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(3, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png",
                "D:\\Users\\User\\Pictures\\a.jpg"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(2, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "C:\\Users\\User\\Pictures\\a.png",
                ""
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("", largestprefix);
            Assert.AreEqual("\\", sourceDirsep);
            Assert.AreEqual(2, fileCount);

            // Unix paths
            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "/home/user/pictures/a.png"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("/home/user/pictures/", largestprefix);
            Assert.AreEqual("/", sourceDirsep);
            Assert.AreEqual(1, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "/home/user/pictures/a.png",
                "/home/user/pictures/b.jpg",
                "/home/user/pictures/c.txt"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("/home/user/pictures/", largestprefix);
            Assert.AreEqual("/", sourceDirsep);
            Assert.AreEqual(3, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "/home/user/pictures/a.png",
                "/home/user/pictures/b.jpg",
                "/home/user2/pictures/c.txt"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("/home/", largestprefix);
            Assert.AreEqual("/", sourceDirsep);
            Assert.AreEqual(3, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "/home/user/pictures/a.png",
                "/media/data/a.png"
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("/", largestprefix);
            Assert.AreEqual("/", sourceDirsep);
            Assert.AreEqual(2, fileCount);

            largestprefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(new string[] {
                "/home/user/pictures/a.png",
                ""
                }, out sourceDirsep, out fileCount);
            Assert.AreEqual("", largestprefix);
            Assert.AreEqual("/", sourceDirsep);
            Assert.AreEqual(2, fileCount);
        }

        [Test]
        [Category("RecoveryTool")]
        public void RecoveryRestorePathMap()
        {
            // Windows source paths
            string restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("C:\\Users\\User\\Pictures\\a.png", "C:\\Users\\User\\Pictures\\", "restore", "\\");
            // Replace the alt directory separator with normal directory separator to compare paths,
            // otherwise the path returned by Path.Combine does not match
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("C:\\Users\\User\\Pictures\\a.png", "C:\\Users\\", "restore", "\\");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "User", "Pictures", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("C:\\Users\\User\\Pictures\\a.png", "C:\\Users\\", "restore" + Path.DirectorySeparatorChar, "\\");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "User", "Pictures", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("C:\\Users\\User\\Pictures\\a.png", "", "restore", "\\");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "C", "Users", "User", "Pictures", "a.png"), restorePath);
            // This is an absolute restore path on Windows and a relative path with backslashes on Unix
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("C:\\Users\\User\\Pictures\\a.png", "", "C:\\Users\\User\\restore", "\\");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("C:\\Users\\User\\restore", "C", "Users", "User", "Pictures", "a.png"), restorePath);

            // Unix source paths
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("/home/user/pictures/a.png", "/home/user/pictures/", "restore", "/");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("/home/user/pictures/a.png", "/home/user/pictures/", "restore" + Path.DirectorySeparatorChar, "/");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("/home/user/pictures/a.png", "/home/", "restore", "/");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "user", "pictures", "a.png"), restorePath);
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("/home/user/pictures/a.png", "/", "restore", "/");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("restore", "home", "user", "pictures", "a.png"), restorePath);
            // This is an absolute restore path on Windows and a relative path with backslashes on Unix
            restorePath = CommandLine.RecoveryTool.Restore.MapToRestorePath("/home/user/pictures/a.png", "/", "C:\\Users\\User\\restore", "/");
            restorePath = restorePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
            Assert.AreEqual(Path.Combine("C:\\Users\\User\\restore", "home", "user", "pictures", "a.png"), restorePath);
        }

        [Test]
        [Category("RecoveryTool")]
        [TestCase("false", "true")]
        [TestCase("true", "false")]
        [TestCase("false", "false")]
        public async Task RecoverAsync(string buildIndexWithFiles, bool reducedMemoryUsage)
        {
            // Files to create in MB.
            int[] fileSizes = [0, 10, 20, 30];
            foreach (int size in fileSizes)
            {
                var data = new byte[size * 1024 * 1024];
                var rng = new Random();
                rng.NextBytes(data);
                File.WriteAllBytes(Path.Combine(this.DATAFOLDER, size + "MB"), data);
            }

            const string subdirectoryName = "subdirectory";
            var subdirectoryPath = Path.Combine(this.DATAFOLDER, subdirectoryName);
            Directory.CreateDirectory(subdirectoryPath);
            foreach (int size in fileSizes)
            {
                var data = new byte[size * 1024 * 1024];
                var rng = new Random();
                rng.NextBytes(data);
                File.WriteAllBytes(Path.Combine(subdirectoryPath, size + "MB"), data);
            }

            // Run a backup.
            var options = new Dictionary<string, string?>(this.TestOptions);
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Download the backend files.
            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloadedFiles");
            Directory.CreateDirectory(downloadFolder);
            var status = CommandLine.RecoveryTool.Program.Main(new[] { "download", $"{backendURL}", $"{downloadFolder}", $"--passphrase={options["passphrase"]}" });
            Assert.AreEqual(0, status);

            // Create the index.
            status = CommandLine.RecoveryTool.Program.Main(new[] { "index", $"{downloadFolder}", $"--build-index-with-files={buildIndexWithFiles}" });
            Assert.AreEqual(0, status);

            // Restore to a different folder.
            var restoreFolder = Path.Combine(this.RESTOREFOLDER, "restoredFiles");
            Directory.CreateDirectory(restoreFolder);
            status = CommandLine.RecoveryTool.Program.Main(new[] { "restore", $"{downloadFolder}", $"--targetpath={restoreFolder}", $"--reduce-memory-use={reducedMemoryUsage}" });
            Assert.AreEqual(0, status);

            TestUtils.AssertDirectoryTreesAreEquivalent(this.DATAFOLDER, restoreFolder, false, "Verifying restore using RecoveryTool.");
        }

        /// <summary>
        /// Files keep their modification time, and empty folders are restored to the same place as in a normal restore
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        [TestCase(false)]
        [TestCase(true)]
        public async Task ModificationTimesAndEmptyFoldersAreRestoredAsync(bool disableVerify)
        {
            var source = Path.Combine(this.DATAFOLDER, "source");
            var emptyFolder = Path.Combine("empty", "below");
            var file = Path.Combine("files", "a.txt");
            var emptyFile = Path.Combine("files", "nothing.txt");
            Directory.CreateDirectory(Path.Combine(source, emptyFolder));
            Directory.CreateDirectory(Path.Combine(source, "files"));
            File.WriteAllText(Path.Combine(source, file), "text");
            File.WriteAllText(Path.Combine(source, emptyFile), "");
            // Before and after a change to summer time, as the list has the times in UTC
            var times = new Dictionary<string, DateTime>
            {
                [file] = new DateTime(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc),
                [emptyFile] = new DateTime(2021, 7, 8, 9, 10, 11, DateTimeKind.Utc)
            };
            foreach (var (path, time) in times)
                File.SetLastWriteTimeUtc(Path.Combine(source, path), time);

            var options = new Dictionary<string, string?>(this.TestOptions) { ["no-encryption"] = "true" };
            options.Remove("passphrase");
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            var normalFolder = Path.Combine(this.RESTOREFOLDER, "normal");
            using (var c = new Controller("file://" + this.TARGETFOLDER, new Dictionary<string, string?>(options) { ["restore-path"] = normalFolder }, null))
                TestUtils.AssertResults(await c.RestoreAsync(null));

            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloaded");
            var restoreFolder = Path.Combine(this.RESTOREFOLDER, "restored");
            Directory.CreateDirectory(downloadFolder);
            Directory.CreateDirectory(restoreFolder);
            Assert.That(CommandLine.RecoveryTool.Program.Main(["download", "file://" + this.TARGETFOLDER, downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["index", downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["restore", downloadFolder, $"--targetpath={restoreFolder}", $"--disable-file-verify={disableVerify}"]), Is.EqualTo(0));

            string[] Entries(string folder) => [.. Directory.GetFileSystemEntries(folder, "*", SearchOption.AllDirectories).Select(x => Path.GetRelativePath(folder, x))];
            Assert.That(Entries(restoreFolder), Is.EquivalentTo(Entries(normalFolder)));
            Assert.That(Entries(restoreFolder), Does.Contain(emptyFolder));
            foreach (var (path, time) in times)
                Assert.That(File.GetLastWriteTimeUtc(Path.Combine(restoreFolder, path)), Is.EqualTo(time), path);
        }

        [Test]
        [Category("RecoveryTool")]
        [TestCase(false)]
        [TestCase(true)]
        public async Task RecompressAsync(bool noEncryption)
        {
            // Files to create in MB.
            int[] fileSizes = [10, 20, 30];
            foreach (int size in fileSizes)
            {
                var data = new byte[size * 1024 * 1024];
                var rng = new Random();
                rng.NextBytes(data);
                File.WriteAllBytes(Path.Combine(this.DATAFOLDER, size + "MB"), data);
            }
            // Run a backup.
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = noEncryption.ToString()
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }
            // Recompress.
            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloadedFiles");
            Directory.CreateDirectory(downloadFolder);
            var status = CommandLine.RecoveryTool.Program.Main(new[] { "recompress", "zip", $"{backendURL}", this.RESTOREFOLDER, $"--passphrase={options["passphrase"]}" });
            Assert.AreEqual(0, status);
        }

        [Test]
        [Category("RecoveryTool")]
        [TestCase(false)]
        [TestCase(true)]
        public async Task RecompressAndRecreateDatabaseAsync(bool noEncryption)
        {
            // Create a small dataset.
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), new byte[] { 1, 2, 3 });

            // Run a backup with default zip compression.
            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = noEncryption.ToString()
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            // Delete the local database.
            File.Delete(options["dbpath"]);

            // Recompress remote files from zip to tzstd and reupload.
            var recompressFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            Directory.CreateDirectory(recompressFolder);
            var status = CommandLine.RecoveryTool.Program.Main(new[] { "recompress", "tzstd", backendURL, recompressFolder, "--reupload", $"--passphrase={options["passphrase"]}" });
            Assert.AreEqual(0, status);

            // Verify that the remote now contains tzstd files and no zip files.
            var remoteFiles = Directory.GetFiles(this.TARGETFOLDER);
            Assert.That(remoteFiles.Any(f => f.EndsWith(".tzstd", StringComparison.OrdinalIgnoreCase)), Is.True, "Remote should contain tzstd files after recompress.");
            Assert.That(remoteFiles.Any(f => f.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)), Is.False, "Remote should not contain zip files after recompress.");

            // Without --reencrypt the files are no longer encrypted, which a backup that uses encryption
            // only accepts when told to
            if (!noEncryption)
            {
                using (var c = new Controller(backendURL, options, null))
                    Assert.That(async () => await c.RepairAsync(), Throws.InstanceOf<Library.Interface.UserInformationException>());
                options["allow-unencrypted-volumes"] = "true";
            }

            // Recreate the local database via Repair.
            using (var c = new Controller(backendURL, options, null))
            {
                var repairResults = await c.RepairAsync();
                Assert.AreEqual(0, repairResults.Errors.Count());
                Assert.AreEqual(0, repairResults.Warnings.Count());
            }

            // The recreated database should have compression-module set to tzstd,
            // because that is the actual compression format now used on the remote.
            using (var db = await Library.Main.Database.Local.LocalDatabase.CreateLocalDatabaseAsync(options["dbpath"], "Test", true, null, System.Threading.CancellationToken.None))
            {
                var dbOptions = await db.GetDbOptionsAsync(System.Threading.CancellationToken.None);
                Assert.That(dbOptions.ContainsKey("compression-module"), Is.True, "Database should contain compression-module option.");
                // This assertion replicates the reported issue: after recreate the database
                // still stores the old compression module (zip) instead of the actual one (tzstd).
                Assert.That(dbOptions["compression-module"], Is.EqualTo("tzstd"), "Recreated database should reflect the actual compression module used by remote files.");
            }
        }

        [Test]
        [Category("RecoveryTool")]
        [TestCase(false)]
        [TestCase(true)]
        public async Task RecompressSameFormatWithReuploadKeepsRemoteFilesAsync(bool noEncryption)
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), new byte[] { 1, 2, 3 });

            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = noEncryption.ToString()
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var remoteFilesBefore = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            File.Delete(options["dbpath"]);

            // Recompressing zip to zip (and re-encrypting with the same module) yields the same remote names,
            // so the reuploaded files must not be deleted afterwards.
            var recompressFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            Directory.CreateDirectory(recompressFolder);
            var args = new List<string> { "recompress", "zip", backendURL, recompressFolder, "--reupload", $"--passphrase={options["passphrase"]}" };
            if (!noEncryption)
                args.Add("--reencrypt");
            var status = CommandLine.RecoveryTool.Program.Main(args.ToArray());
            Assert.AreEqual(0, status);

            var remoteFilesAfter = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.That(remoteFilesAfter, Is.EqualTo(remoteFilesBefore));

            using (var c = new Controller(backendURL, options, null))
            {
                var repairResults = await c.RepairAsync();
                Assert.AreEqual(0, repairResults.Errors.Count());
                Assert.AreEqual(0, repairResults.Warnings.Count());
            }
        }

        [Test]
        [Category("RecoveryTool")]
        public async Task RecompressReencryptWarnsAboutUnencryptedFilesAsync()
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), new byte[] { 1, 2, 3 });

            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = "true"
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var remoteFilesBefore = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();

            var recompressFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            Directory.CreateDirectory(recompressFolder);
            var output = new StringWriter();
            var originalOut = Console.Out;
            int status;
            try
            {
                Console.SetOut(output);
                status = CommandLine.RecoveryTool.Program.Main(new[] { "recompress", "zip", backendURL, recompressFolder, "--reupload", "--reencrypt", "--passphrase=abc" });
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            var consoleOutput = output.ToString();
            Assert.AreEqual(0, status, consoleOutput);
            Assert.That(consoleOutput, Does.Contain("are not encrypted, so --reencrypt has no effect on them"));

            // The files are still uploaded without encryption
            var remoteFilesAfter = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.That(remoteFilesAfter, Is.EqualTo(remoteFilesBefore));
        }
        [Test]
        [Category("RecoveryTool")]
        [TestCase(false)]
        [TestCase(true)]
        public async Task RecompressSaysWhenTheEncryptionIsLostAsync(bool newPassphrase)
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), new byte[] { 1, 2, 3 });

            var options = new Dictionary<string, string>(this.TestOptions);
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var remoteFilesBefore = Directory.GetFiles(this.TARGETFOLDER).OrderBy(x => x).ToDictionary(x => Path.GetFileName(x), File.ReadAllBytes);
            Assert.That(remoteFilesBefore.Keys, Has.All.EndsWith(".aes"));

            // The --reencrypt option is left out, which is easy to do with a new passphrase
            var recompressFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            Directory.CreateDirectory(recompressFolder);
            var args = new List<string> { "recompress", "zip", backendURL, recompressFolder, "--reupload", $"--passphrase={options["passphrase"]}" };
            if (newPassphrase)
                args.Add("--new-passphrase=changed");

            var output = new StringWriter();
            var originalOut = Console.Out;
            int status;
            try
            {
                Console.SetOut(output);
                status = CommandLine.RecoveryTool.Program.Main(args.ToArray());
            }
            finally
            {
                Console.SetOut(originalOut);
            }

            var consoleOutput = output.ToString();
            var remoteFilesAfter = Directory.GetFiles(this.TARGETFOLDER).OrderBy(x => x).ToDictionary(x => Path.GetFileName(x), File.ReadAllBytes);
            if (newPassphrase)
            {
                // A new passphrase asks for encrypted files, so nothing is changed
                Assert.AreEqual(100, status, consoleOutput);
                Assert.That(consoleOutput, Does.Contain("--new-passphrase option requires --reencrypt or --add-encryption"));
                Assert.That(remoteFilesAfter, Is.EqualTo(remoteFilesBefore));
            }
            else
            {
                // Removing the encryption is allowed, but not without a word
                Assert.AreEqual(0, status, consoleOutput);
                Assert.That(consoleOutput, Does.Contain($"{remoteFilesBefore.Count} of {remoteFilesBefore.Count} files are encrypted, and without --reencrypt they are uploaded without encryption"));
                Assert.That(remoteFilesAfter.Keys, Has.None.EndsWith(".aes"));
            }
        }

        [Test]
        [Category("RecoveryTool")]
        public async Task RecompressAddEncryptionEncryptsUnencryptedFilesAsync()
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), new byte[] { 1, 2, 3 });

            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = "true"
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
            {
                var backupResults = await c.BackupAsync(new[] { this.DATAFOLDER });
                Assert.AreEqual(0, backupResults.Errors.Count());
                Assert.AreEqual(0, backupResults.Warnings.Count());
            }

            var remoteFilesBefore = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            File.Delete(options["dbpath"]);

            var recompressFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            Directory.CreateDirectory(recompressFolder);
            var status = CommandLine.RecoveryTool.Program.Main(new[] { "recompress", "zip", backendURL, recompressFolder, "--reupload", "--add-encryption", "--passphrase=abc" });
            Assert.AreEqual(0, status);

            var remoteFilesAfter = Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName).OrderBy(x => x).ToArray();
            Assert.That(remoteFilesAfter, Is.EqualTo(remoteFilesBefore.Select(x => x + ".aes").ToArray()));

            options.Remove("no-encryption");
            options["passphrase"] = "abc";
            using (var c = new Controller(backendURL, options, null))
            {
                var repairResults = await c.RepairAsync();
                Assert.AreEqual(0, repairResults.Errors.Count());
                Assert.AreEqual(0, repairResults.Warnings.Count());
            }

            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.TestAsync(long.MaxValue));
        }

        /// <summary>
        /// Files on a network share are kept apart when there are also files on a drive
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        public void APathOnANetworkShareIsRestoredBelowTheTarget()
        {
            var paths = new[] { @"C:\data\a.txt", @"\\server\share\b.txt" };
            var prefix = CommandLine.RecoveryTool.Restore.GetLargestPrefix(paths, out var separator, out _);
            var mapped = paths.Select(x => CommandLine.RecoveryTool.Restore.MapToRestorePath(x, prefix, this.RESTOREFOLDER, separator));

            Assert.That(mapped, Is.EqualTo(new[] {
                Path.Combine(this.RESTOREFOLDER, "C", "data", "a.txt"),
                Path.Combine(this.RESTOREFOLDER, "server", "share", "b.txt")
            }));
        }

        /// <summary>
        /// Without a dlist file, the commands say what is missing
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        [TestCase("list")]
        [TestCase("restore")]
        [TestCase("restore", "0")]
        public void TheCommandsSayThatThereIsNoListFile(string command, string version = null)
        {
            File.WriteAllText(Path.Combine(this.TARGETFOLDER, "index.txt"), "");
            var args = new[] { command, this.TARGETFOLDER, version }.Where(x => x != null).ToArray();

            var output = new StringWriter();
            var original = Console.Out;
            Console.SetOut(output);
            try
            {
                Assert.That(CommandLine.RecoveryTool.Program.Main(args), Is.EqualTo(200));
            }
            finally
            {
                Console.SetOut(original);
            }

            Assert.That(output.ToString(), Does.StartWith("No dlist files were found"));
        }

        /// <summary>
        /// A file that could not be uploaded is uploaded when the command is run again
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        [TestCase("tzstd", false)]
        [TestCase("tzstd", true)]
        [TestCase("zip", true)]
        public async Task RecompressAgainUploadsWhatTheFirstRunCouldNotAsync(string module, bool newPassphrase)
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), [1, 2, 3]);
            var options = new Dictionary<string, string?>(this.TestOptions);
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));
            File.Delete(options["dbpath"]);

            // The run ended after the dblock file was made, and before it was uploaded
            var workFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            var dblock = Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").Single();
            var leftOver = Path.Combine(workFolder, Path.GetFileName(dblock).Replace(".zip.", $".{module}."));
            Directory.CreateDirectory(workFolder);
            File.WriteAllBytes(leftOver, [1, 2, 3]);

            var args = new List<string> { "recompress", module, backendURL, workFolder, "--reupload", "--reencrypt", $"--passphrase={options["passphrase"]}" };
            if (newPassphrase)
            {
                args.Add("--new-passphrase=changed");
                options["passphrase"] = "changed";
            }

            Assert.That(CommandLine.RecoveryTool.Program.Main(args.ToArray()), Is.EqualTo(0));
            Assert.That(Directory.GetFiles(workFolder), Is.Empty);
            Assert.That(Directory.GetFiles(this.TARGETFOLDER).Select(Path.GetFileName), Has.All.EndsWith($".{module}.aes"));

            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.RepairAsync());
            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.TestAsync(100));
        }

        /// <summary>
        /// A file that the first run uploaded, and did not remove, is not processed again
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        public async Task RecompressAgainKeepsWhatIsAlreadyUploadedAsync()
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), [1, 2, 3]);
            var options = new Dictionary<string, string?>(this.TestOptions);
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));
            File.Delete(options["dbpath"]);

            var workFolder = Path.Combine(this.RESTOREFOLDER, "recompressed");
            var dblock = Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").Single();
            var contents = File.ReadAllBytes(dblock);
            Directory.CreateDirectory(workFolder);
            File.Copy(dblock, Path.Combine(workFolder, Path.GetFileName(dblock)));

            Assert.That(CommandLine.RecoveryTool.Program.Main(["recompress", "zip", backendURL, workFolder, "--reupload", "--reencrypt", $"--passphrase={options["passphrase"]}"]), Is.EqualTo(0));
            Assert.That(Directory.GetFiles(workFolder), Is.Empty);
            // The encryption uses a new salt each time, so another upload would have changed the file
            Assert.That(File.ReadAllBytes(dblock), Is.EqualTo(contents));

            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.RepairAsync());
        }

        /// <summary>
        /// A filter with only include rules leaves out every file that no rule matches, as it
        /// does for a normal restore. The recovery tool returned those files too, so
        /// "--include=*.txt" listed and restored every file (#5242).
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        public async Task IncludeFilterSelectsOnlyTheMatchingFilesAsync()
        {
            var source = Path.Combine(this.DATAFOLDER, "source");
            Directory.CreateDirectory(source);
            File.WriteAllText(Path.Combine(source, "a.txt"), "text");
            File.WriteAllText(Path.Combine(source, "b.dat"), "data");

            var options = new Dictionary<string, string?>(this.TestOptions) { ["no-encryption"] = "true" };
            options.Remove("passphrase");
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloaded");
            var restoreFolder = Path.Combine(this.RESTOREFOLDER, "restored");
            Directory.CreateDirectory(downloadFolder);
            Directory.CreateDirectory(restoreFolder);
            Assert.That(CommandLine.RecoveryTool.Program.Main(["download", "file://" + this.TARGETFOLDER, downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["index", downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["restore", downloadFolder, $"--targetpath={restoreFolder}", "--include=*.txt"]), Is.EqualTo(0));

            var restored = Directory.GetFiles(restoreFolder, "*", SearchOption.AllDirectories).Select(Path.GetFileName).ToArray();
            Assert.That(restored, Is.EquivalentTo(new[] { "a.txt" }), "Only the files that the include filter matches are restored");
        }

        [Test]
        [Category("RecoveryTool")]
        public async Task RestoreWithMissingBlock_SavesDamagedFileForNewTargetAndProtectsExistingFileAsync()
        {
            var source = Path.Combine(this.DATAFOLDER, "partial-source");
            Directory.CreateDirectory(source);
            var payload = new byte[300 * 1024];
            new Random(99).NextBytes(payload);
            var sourceFile = Path.Combine(source, "sample.bin");
            File.WriteAllBytes(sourceFile, payload);

            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = "true",
                ["dblock-size"] = "60kb",
                ["blocksize"] = "10kb"
            };
            options.Remove("passphrase");
            using (var c = new Controller("file://" + this.TARGETFOLDER, options, null))
                TestUtils.AssertResults(await c.BackupAsync([source]));

            // Remove one dblock volume so sample.bin can only be partially restored.
            // The volume names are random; the volume holding the blocklist is kept,
            // as without the blocklist no block of the file can be placed at all.
            var dblocks = Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").OrderBy(x => x).ToArray();
            Assert.That(dblocks.Length, Is.GreaterThanOrEqualTo(2), "Expected multiple dblock volumes");
            var dataOnlyVolumes = new HashSet<string>();
            await using (var db = await Library.SQLiteHelper.SQLiteLoader.LoadConnectionAsync(this.DBFILE))
            await using (var cmd = db.CreateCommand())
            {
                cmd.CommandText = @"SELECT DISTINCT ""RemoteVolume"".""Name"" FROM ""Block"" JOIN ""RemoteVolume"" ON ""RemoteVolume"".""ID"" = ""Block"".""VolumeID"" WHERE ""Block"".""Size"" = 10240 AND ""Block"".""VolumeID"" NOT IN (SELECT ""B"".""VolumeID"" FROM ""BlocklistHash"" JOIN ""Block"" ""B"" ON ""B"".""Hash"" = ""BlocklistHash"".""Hash"")";
                await using var reader = await cmd.ExecuteReaderAsync();
                while (await reader.ReadAsync())
                    dataOnlyVolumes.Add(reader.GetString(0));
            }
            File.Delete(dblocks.Last(x => dataOnlyVolumes.Contains(Path.GetFileName(x))));

            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "dl-partial");
            Directory.CreateDirectory(downloadFolder);
            Assert.That(CommandLine.RecoveryTool.Program.Main(["download", "file://" + this.TARGETFOLDER, downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["index", downloadFolder]), Is.EqualTo(0));

            // 1. New target path: damaged file must actually be saved and exit code must remain 1
            var newRestoreFolder = Path.Combine(this.RESTOREFOLDER, "restored-new");
            Directory.CreateDirectory(newRestoreFolder);
            var exitNew = CommandLine.RecoveryTool.Program.Main(["restore", downloadFolder, $"--targetpath={newRestoreFolder}"]);
            Assert.AreEqual(1, exitNew, "Damaged restore must return error exit code 1");
            var restoredNewFile = Directory.GetFiles(newRestoreFolder, "sample.bin", SearchOption.AllDirectories).SingleOrDefault();
            Assert.IsNotNull(restoredNewFile, "Partially recovered file must be saved when destination does not exist");
            Assert.Greater(new FileInfo(restoredNewFile!).Length, 0);

            // 2. Existing target file: must NOT be overwritten by damaged output and exit code must remain 1
            var existingRestoreFolder = Path.Combine(this.RESTOREFOLDER, "restored-existing");
            Directory.CreateDirectory(existingRestoreFolder);
            var relativePath = Path.GetRelativePath(newRestoreFolder, restoredNewFile!);
            var existingTargetFile = Path.Combine(existingRestoreFolder, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(existingTargetFile)!);
            var originalContent = System.Text.Encoding.UTF8.GetBytes("EXISTING-GOOD-CONTENT");
            File.WriteAllBytes(existingTargetFile, originalContent);

            var exitExisting = CommandLine.RecoveryTool.Program.Main(["restore", downloadFolder, $"--targetpath={existingRestoreFolder}"]);
            Assert.AreEqual(1, exitExisting, "Damaged restore over existing target must return exit code 1");
            Assert.AreEqual(originalContent, File.ReadAllBytes(existingTargetFile), "Existing destination file must not be overwritten");
        }

        /// <summary>
        /// The intact blocks of a cut off volume are restored
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        [TestCase(false, false)]
        [TestCase(false, true)]
        [TestCase(true, false)]
        public async Task TheIntactBlocksOfACutOffVolumeAreRestoredAsync(bool encrypted, bool disableWrappedZip)
        {
            const int fileCount = 8;
            const int fileSize = 40 * 1024;
            for (var i = 0; i < fileCount; i++)
            {
                var data = new byte[fileSize];
                new Random(i).NextBytes(data);
                File.WriteAllBytes(Path.Combine(this.DATAFOLDER, $"{i}.bin"), data);
            }

            var options = new Dictionary<string, string?>(this.TestOptions)
            {
                ["no-encryption"] = (!encrypted).ToString(),
                ["blocksize"] = "50kb",
                ["dblock-size"] = "10mb"
            };
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, options, null))
                TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));

            // Losing the end also loses the central directory of the zip file
            var dblock = Directory.GetFiles(this.TARGETFOLDER, "*.dblock.*").Single();
            using (var fs = File.OpenWrite(dblock))
                fs.SetLength(fs.Length * 3 / 4);

            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloaded");
            var restoreFolder = Path.Combine(this.RESTOREFOLDER, "restored");
            Assert.That(CommandLine.RecoveryTool.Program.Main(["download", backendURL, downloadFolder, $"--passphrase={options["passphrase"]}"]), Is.EqualTo(encrypted ? 200 : 0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["index", downloadFolder]), Is.EqualTo(0));
            Assert.That(CommandLine.RecoveryTool.Program.Main(["restore", downloadFolder, $"--targetpath={restoreFolder}", $"--disable-wrapped-zip={disableWrappedZip}"]), Is.EqualTo(1));

            var restored = Directory.GetFiles(restoreFolder);
            Assert.That(restored.Length, Is.InRange(fileCount / 2, fileCount - 1));
            foreach (var file in restored)
                Assert.That(File.ReadAllBytes(file), Is.EqualTo(File.ReadAllBytes(Path.Combine(this.DATAFOLDER, Path.GetFileName(file)))), file);
        }

        /// <summary>
        /// Nothing is kept of the volumes when the passphrase is wrong
        /// </summary>
        [Test]
        [Category("RecoveryTool")]
        public async Task NothingIsKeptWithAWrongPassphraseAsync()
        {
            File.WriteAllBytes(Path.Combine(this.DATAFOLDER, "file.txt"), [1, 2, 3]);
            var backendURL = "file://" + this.TARGETFOLDER;
            using (var c = new Controller(backendURL, new Dictionary<string, string?>(this.TestOptions), null))
                TestUtils.AssertResults(await c.BackupAsync([this.DATAFOLDER]));

            var downloadFolder = Path.Combine(this.RESTOREFOLDER, "downloaded");
            Assert.That(CommandLine.RecoveryTool.Program.Main(["download", backendURL, downloadFolder, "--passphrase=wrong"]), Is.EqualTo(200));
            Assert.That(Directory.GetFiles(downloadFolder), Is.Empty);
        }
    }
}
