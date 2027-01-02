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
using Duplicati.Library.Compression.ZipCompression;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using NUnit.Framework;
using System.Threading.Tasks;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    public class ZipFallbackTest : BasicSetupHelper
    {
        private static async Task DeleteDatabaseWithRetryAsync(string path)
        {
            const int maxAttempts = 10;

            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    File.Delete(path);
                    return;
                }
                catch (IOException) when (OperatingSystem.IsWindows() && attempt < maxAttempts)
                {
                    // Windows can retain SQLite file handles until pending finalizers complete.
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
            }
        }

        [Test]
        [Category("Targeted")]
        public async Task FallbackToSharpCompressOnDecompressLzmaStreamsAsync()
        {
            var testopts = TestOptions;
            testopts["zip-compression-method"] = "lzma";
            testopts["zip-compression-library"] = "SharpCompress";
            testopts["blocksize"] = "50kb";

            var data = new byte[1024 * 1024 * 10];
            File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), data);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var r = await c.BackupAsync(new string[] { DATAFOLDER });
                Assert.AreEqual(0, r.Errors.Count());
                Assert.AreEqual(0, r.Warnings.Count());
            }

            // Delete the local database
            await DeleteDatabaseWithRetryAsync(DBFILE);

            // Switch back to built-in compression
            testopts.Remove("zip-compression-method");
            testopts["zip-compression-library"] = "Auto";

            // Recreate the database
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var r = await c.RepairAsync();
                Assert.AreEqual(0, r.Errors.Count());
                // Ensure that we get warnings for the fallback, one for the dlist and one for the dindex
                Assert.AreEqual(2, r.Warnings.Count());
                Assert.That(r.Warnings.All(x => x.Contains("lzma", StringComparison.OrdinalIgnoreCase)));
            }

            // Restore files
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { restore_path = RESTOREFOLDER }), null))
            {
                var r = await c.RestoreAsync(null);
                Assert.AreEqual(0, r.Errors.Count());
                // Ensure that we get warnings for the fallback, one for the dblock file
                Assert.AreEqual(1, r.Warnings.Count());
                Assert.That(r.Warnings.All(x => x.Contains("lzma", StringComparison.OrdinalIgnoreCase)));
            }

            TestUtils.AssertDirectoryTreesAreEquivalent(DATAFOLDER, RESTOREFOLDER, true, "Restore");

        }

        /// <summary>
        /// The warning for an entry the built-in library cannot read names the entry and the
        /// file at the destination, so the user can tell which volume it was
        /// </summary>
        [Test]
        [Category("Targeted")]
        public async Task TheLzmaFallbackWarningNamesTheEntryAndTheRemoteFileAsync()
        {
            var testopts = TestOptions;
            testopts["zip-compression-method"] = "lzma";
            testopts["zip-compression-library"] = "SharpCompress";
            testopts["blocksize"] = "50kb";

            File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), new byte[1024 * 1024]);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await c.BackupAsync(new string[] { DATAFOLDER }));

            var remoteFiles = Directory.GetFiles(TARGETFOLDER).Select(Path.GetFileName).ToList();
            testopts.Remove("zip-compression-method");
            testopts["zip-compression-library"] = "Auto";

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { restore_path = RESTOREFOLDER }), null))
            {
                var r = await c.RestoreAsync(null);
                Assert.AreEqual(0, r.Errors.Count());
                var warning = r.Warnings.Single();
                var dblock = remoteFiles.Single(x => x!.Contains(".dblock.", StringComparison.Ordinal));
                Assert.That(warning, Does.Contain($"in the archive {dblock}"));
                Assert.That(warning, Does.Contain("--zip-compression-method"));
            }
        }

        [Test]
        [Category("Targeted")]
        [TestCase("zip-sc")]
        [TestCase("zip-io")]
        public async Task SupportZip64WithDefaultSettingsAsync(string module)
        {
            // Zip64 is needed from 4 GiB, and the time of the test follows the size of the file,
            // so the file is only a little larger than that
            const long testfileSize = 4L * 1024 * 1024 * 1024 + 64 * 1024 * 1024;
            var testopts = TestOptions;
            testopts["blocksize"] = "50kb";

            if (module == "zip-sc")
            {
                module = "zip";
                testopts["zip-compression-library"] = "SharpCompress";
            }
            else if (module == "zip-io")
            {
                module = "zip";
                testopts["zip-compression-library"] = "BuiltIn";
            }

            string tempfilename;
            // Create a file that needs Zip64
            using var tempfile = new TempFile();
            {
                tempfilename = Path.GetFileName(tempfile.Name);
                using (var fs = File.OpenWrite(tempfile))
                    fs.SetLength(testfileSize);

                var data = new byte[1024 * 1024 * 10];
                File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), data);
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { control_files = tempfile.Name }), null))
                    TestUtils.AssertResults(await c.BackupAsync(new string[] { DATAFOLDER }));
            }

            // Delete the local database
            await DeleteDatabaseWithRetryAsync(DBFILE);

            // Recreate the database
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await c.RepairAsync());

            var restoredfile = Path.Combine(RESTOREFOLDER, tempfilename);
            try
            {
                // Restore control file
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts.Expand(new { restore_path = RESTOREFOLDER }), null))
                    TestUtils.AssertResults(await c.RestoreControlFilesAsync(["*"]));

                // Check that the control file was restored
                Assert.That(File.Exists(restoredfile), Is.True, "Control file was not restored");
                Assert.That(new FileInfo(restoredfile).Length, Is.EqualTo(testfileSize), "Control file had wrong size");
            }
            finally
            {
                // Delete the control file
                File.Delete(restoredfile);
            }

        }

        /// <summary>
        /// Changes the number of entries in an archive, which the built-in library then refuses
        /// </summary>
        private static void WriteWrongEntryCount(byte[] bytes)
        {
            var eocd = bytes.Length - 22;
            Assert.AreEqual(0x06054b50, BitConverter.ToInt32(bytes, eocd), "The archive should end with the end of central directory record");
            // The entries on this disk and in total
            BitConverter.GetBytes((short)1).CopyTo(bytes, eocd + 8);
            BitConverter.GetBytes((short)1).CopyTo(bytes, eocd + 10);
        }

        [Test]
        [Category("Targeted")]
        [TestCase("dlist")]
        [TestCase("dindex")]
        [TestCase("dblock")]
        public async Task TheWarningNamesTheRemoteFileAsync(string type)
        {
            var testopts = TestOptions;
            testopts["no-encryption"] = "true";
            testopts.Remove("passphrase");
            testopts["blocksize"] = "50kb";

            File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), new byte[1024 * 1024]);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                TestUtils.AssertResults(await c.BackupAsync(new string[] { DATAFOLDER }));

            await DeleteDatabaseWithRetryAsync(DBFILE);

            // Without the index files, the recreate reads the block files
            if (type == "dblock")
                foreach (var file in Directory.GetFiles(TARGETFOLDER, "*.dindex.zip"))
                    File.Delete(file);

            var path = Directory.GetFiles(TARGETFOLDER, $"*.{type}.zip").Single();
            var bytes = File.ReadAllBytes(path);
            WriteWrongEntryCount(bytes);
            File.WriteAllBytes(path, bytes);

            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
            {
                var r = await c.RepairAsync();
                Assert.AreEqual(0, r.Errors.Count());
                var warning = r.Warnings.First(x => x.Contains("SharpCompress"));
                Assert.That(warning, Does.Contain(Path.GetFileName(path)));
            }
        }

        [Test]
        [Category("Targeted")]
        public void AnArchiveTheBuiltInLibraryRefusesIsReadWithAWarningThatSaysSo()
        {
            // #6251: archives written by older versions can carry a wrong entry count in the
            // end of central directory record. The built-in library refuses them, SharpCompress
            // reads them, and the warning said "Failed to create built-in ZIP archive"
            using var archive = new MemoryStream();
            using (var zip = new System.IO.Compression.ZipArchive(archive, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                foreach (var name in new[] { "a.txt", "b.txt" })
                    using (var writer = new StreamWriter(zip.CreateEntry(name).Open()))
                        writer.Write("data of " + name);
            }

            var bytes = archive.ToArray();
            WriteWrongEntryCount(bytes);

            var messages = new System.Collections.Concurrent.ConcurrentQueue<Library.Logging.LogEntry>();
            string[] files;
            using (Library.Logging.Log.StartIsolatingScope(true))
            using (Library.Logging.Log.StartScope(messages.Enqueue))
            using (var stream = new MemoryStream(bytes))
            using (var reader = new Library.Compression.ZipCompression.FileArchiveZip(stream, Library.Interface.ArchiveMode.Read, new System.Collections.Generic.Dictionary<string, string?>()))
                files = reader.ListFiles(null);

            Assert.That(files, Is.EquivalentTo(new[] { "a.txt", "b.txt" }), "SharpCompress should read the archive");
            var warning = messages.Single(x => x.Id == "system-io-compression-error");
            Assert.That(warning.FormattedMessage, Does.Not.Contain("create"), "Only reading falls back, so the warning should not talk about creating the archive");
            Assert.That(warning.FormattedMessage, Does.Contain("SharpCompress"));
        }

        /// <summary>
        /// An archive that lost its end has no central directory, but the entries before the cut are read
        /// </summary>
        [Test]
        [Category("Targeted")]
        public void TheCompleteEntriesOfACutOffArchiveAreRead()
        {
            var options = new Dictionary<string, string?>();
            var contents = Enumerable.Range(0, 5).ToDictionary(i => $"{i}.bin", i =>
            {
                var data = new byte[10 * 1024];
                new Random(i).NextBytes(data);
                return data;
            });

            using var stream = new MemoryStream();
            using (var archive = new FileArchiveZip(stream, ArchiveMode.Write, options))
                foreach (var (name, data) in contents)
                    using (var entry = archive.CreateFile(name, CompressionHint.Noncompressible, DateTime.UtcNow))
                        entry.Write(data);

            // The cut is in the fourth entry
            stream.SetLength(35 * 1024);

            using (var archive = new FileArchiveZip(stream, ArchiveMode.Read, options))
            {
                Assert.That(archive.ListFiles(null), Is.EqualTo(new[] { "0.bin", "1.bin", "2.bin" }));

                // In another order than they are stored in
                foreach (var name in new[] { "2.bin", "0.bin", "1.bin" })
                {
                    using var entry = archive.OpenRead(name)!;
                    using var data = new MemoryStream();
                    entry.CopyTo(data);
                    Assert.That(data.ToArray(), Is.EqualTo(contents[name]), name);
                }
            }

            Assert.That(stream.CanRead, Is.True, "The stream belongs to the caller");
        }
    }
}
