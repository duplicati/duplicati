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
using Duplicati.Library.Logging;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    [Category("Compression")]
    public class CompressionTests : BasicSetupHelper
    {
        /// <summary>
        /// Some of the methods that could be chosen cannot be written to a zip archive, and the backup failed
        /// </summary>
        [Test]
        public void EveryZipCompressionMethodCanBeWrittenAndRead()
        {
            var data = new byte[200_000];
            new Random(1).NextBytes(data.AsSpan(0, 100_000));

            // The zip module is built in and always has its commands
            var methods = Library.DynamicLoader.CompressionLoader.GetSupportedCommands("zip")!.Single(x => x.Name == "zip-compression-method").ValidValues;
            Assert.That(methods, Does.Contain("Deflate"));
            Assert.Multiple(() =>
            {
                // Asserted above to contain values
                foreach (var method in methods!)
                    Assert.That(() =>
                    {
                        var opts = new Dictionary<string, string?> { ["zip-compression-method"] = method };
                        using var stream = new MemoryStream();
                        // The zip module is built in, so it is always found
                        using (var zip = Library.DynamicLoader.CompressionLoader.GetModule("zip", stream, Library.Interface.ArchiveMode.Write, opts)!)
                        using (var entry = zip.CreateFile("sample", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                            entry.Write(data, 0, data.Length);

                        using var written = new MemoryStream(stream.ToArray());
                        // The zip module is built in, so it is always found
                        using var reader = Library.DynamicLoader.CompressionLoader.GetModule("zip", written, Library.Interface.ArchiveMode.Read, [])!;
                        using var contents = new MemoryStream();
                        // The file was written just above
                        using (var entry = reader.OpenRead("sample")!)
                            entry.CopyTo(contents);
                        return contents.ToArray();
                    }, Is.EqualTo(data), method);
            });
        }

        [TestCase("zip-io")]
        [TestCase("zip-sc")]
        public void TestCompressionHints(string module)
        {
            const int TESTSIZE = 1024 * 1024;

            using (var tf0 = new MemoryStream())
            using (var tf1 = new MemoryStream())
            {
                var opts = new Dictionary<string, string?>();
                opts["zip-compression-level"] = "9";

                if (module == "zip-sc")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "SharpCompress";
                }
                else if (module == "zip-io")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "BuiltIn";
                }

                // The zip module is built in, so it is always found
                using (var z0 = Library.DynamicLoader.CompressionLoader.GetModule(module, tf0, Library.Interface.ArchiveMode.Write, opts)!)
                using (var fs0 = z0.CreateFile("sample", Library.Interface.CompressionHint.Noncompressible, DateTime.Now))
                    fs0.Write(new byte[TESTSIZE], 0, TESTSIZE);

                // The zip module is built in, so it is always found
                using (var z1 = Library.DynamicLoader.CompressionLoader.GetModule(module, tf1, Library.Interface.ArchiveMode.Write, opts)!)
                using (var fs1 = z1.CreateFile("sample", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                    fs1.Write(new byte[TESTSIZE], 0, TESTSIZE);


                if (tf0.Length < TESTSIZE)
                    throw new Exception("Compression hint non-compressible is not honored");

                if (tf1.Length > tf0.Length * 0.25)
                    throw new Exception("Compression is not applied");
            }
        }

        /// <summary>
        /// Test compression reversibility
        /// </summary>
        /// <param name="module"></param>
        [TestCase("zip-sc")]
        [TestCase("zip-io")]
        public void TestCompressionReversibility(string module)
        {
            const int TESTSIZE = 1024 * 1024;
            var testset1 = Enumerable.Range(0, TESTSIZE).Select(i => (byte)((i * 22695477) % 257));
            var testset2 = Enumerable.Range(0, TESTSIZE).Select(i => (byte)((i * 48271) % 257));

            using (var stream = new MemoryStream())
            {
                var opts = new Dictionary<string, string?>();
                opts["zip-compression-level"] = "9";

                if (module == "zip-sc")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "SharpCompress";
                }
                else if (module == "zip-io")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "BuiltIn";
                }

                // Compress test streams
                // The zip module is built in, so it is always found
                using (var z0 = Library.DynamicLoader.CompressionLoader.GetModule(module, stream, Library.Interface.ArchiveMode.Write, opts)!)
                {
                    // Add two files to the archive
                    using (var fs1 = z0.CreateFile("sample1", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                        fs1.Write(testset1.ToArray(), 0, TESTSIZE);

                    using (var fs1 = z0.CreateFile("sample2", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                        fs1.Write(testset2.ToArray(), 0, TESTSIZE);
                }

                Console.WriteLine("Compression rate for module {0}: {1:0.00}%", module, 100.0 * stream.Length / (TESTSIZE * 2));
                // Decompress
                // The zip module is built in, so it is always found
                using (var z0 = Library.DynamicLoader.CompressionLoader.GetModule(module, stream, Library.Interface.ArchiveMode.Read, opts)!)
                {
                    // Get files list
                    var files = z0.ListFiles(null);


                    // Read second file
                    using (var fd = z0.OpenRead(files[1]))
                    {
                        // The name comes from the listing, so the file exists
                        var match = CompareStreamToContent(fd!, testset2);
                        if (!match)
                            throw new Exception("Decompressed file sample2 contents do not match the source file.");
                    }

                    // Read first file
                    using (var fd = z0.OpenRead(files[0]))
                    {
                        // The name comes from the listing, so the file exists
                        var match = CompareStreamToContent(fd!, testset1);
                        if (!match)
                            throw new Exception("Decompressed file sample1 contents do not match the source file.");
                    }
                }
            }
        }

        private static bool CompareStreamToContent(Stream stream, IEnumerable<byte> content)
        {
            // Previous slower version relies on ReadByte() which is not representative of common use
            //return content.All(b => b == stream.ReadByte()) && stream.ReadByte() == -1;

            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var result = ms.ToArray();
            var expected = content.ToArray();

            return result.SequenceEqual(expected);

        }

        /// <summary>
        /// An archive written with '\' as the separator, as some older tools did on Windows, is read with '/'.
        /// A file that is reported as present must also be readable by the same name.
        /// </summary>
        /// <param name="module">The compression module</param>
        [TestCase("zip-sc")]
        [TestCase("zip-io")]
        public void AFileWrittenWithABackslashIsReadByItsForwardSlashName(string module)
        {
            var content = new byte[] { 1, 2, 3, 4, 5 };
            using var stream = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            using (var entry = archive.CreateEntry("vol\\block").Open())
                entry.Write(content);

            var opts = new Dictionary<string, string?>
            {
                ["zip-compression-library"] = module == "zip-sc" ? "SharpCompress" : "BuiltIn"
            };

            stream.Position = 0;
            // The zip module is built in, so it is always found
            using var zip = Library.DynamicLoader.CompressionLoader.GetModule("zip", stream, Library.Interface.ArchiveMode.Read, opts)!;
            Assert.That(zip.FileExists("vol/block"), Is.True, "The file should be found by its forward slash name");

            using var read = zip.OpenRead("vol/block");
            Assert.That(read, Is.Not.Null, "A file that is found should also be readable by the same name");
            using var copy = new MemoryStream();
            read!.CopyTo(copy);
            Assert.That(copy.ToArray(), Is.EqualTo(content));
        }

        /// <summary>
        /// When a name is in an archive twice, the file that is read is the one the listing and
        /// the time stamp come from: the last one, for both libraries.
        /// </summary>
        /// <param name="module">The compression module</param>
        [TestCase("zip-sc")]
        [TestCase("zip-io")]
        public void ADuplicateNameReadsTheLastEntry(string module)
        {
            using var stream = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(stream, System.IO.Compression.ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var entry = archive.CreateEntry("sample").Open())
                    entry.WriteByte(1);
                using (var entry = archive.CreateEntry("sample").Open())
                    entry.WriteByte(2);
            }

            var opts = new Dictionary<string, string?>
            {
                ["zip-compression-library"] = module == "zip-sc" ? "SharpCompress" : "BuiltIn"
            };

            stream.Position = 0;
            // The zip module is built in, so it is always found
            using var zip = Library.DynamicLoader.CompressionLoader.GetModule("zip", stream, Library.Interface.ArchiveMode.Read, opts)!;
            using var read = zip.OpenRead("sample");
            Assert.That(read!.ReadByte(), Is.EqualTo(2), "The last entry for the name should be read");
        }

        /// <summary>
        /// Despite archives being able to store multiple files with the same name, this should not leak into the application
        /// </summary>
        /// <param name="module">The compression module</param>
        [TestCase("zip-sc")]
        [TestCase("zip-io")]
        public void TestMaskingDuplicates(string module)
        {
#if !DEBUG
            // The duplicate-entry warning is only emitted in unittest mode,
            // and the "unittest-mode" option only exists in DEBUG builds,
            // so a release build logs it as verbose instead
            Assert.Ignore("The duplicate archive entry warning requires a DEBUG build");
#else
            using (var stream = new MemoryStream())
            {
                var opts = new Dictionary<string, string?>();
                opts["zip-compression-level"] = "9";
                opts["unittest-mode"] = "true";

                if (module == "zip-sc")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "SharpCompress";
                }
                else if (module == "zip-io")
                {
                    module = "zip";
                    opts["zip-compression-library"] = "BuiltIn";
                }

                // Build archive with duplicate entries
                // The zip module is built in, so it is always found
                using (var z0 = Library.DynamicLoader.CompressionLoader.GetModule(module, stream, Library.Interface.ArchiveMode.Write, opts)!)
                {
                    // Add two identical files to the archive
                    using (var fs = z0.CreateFile("sample", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                        fs.Write(new byte[1024]);

                    try
                    {
                        using (var fs = z0.CreateFile("sample", Library.Interface.CompressionHint.Compressible, DateTime.Now))
                            fs.Write(new byte[1024]);
                    }
                    catch
                    {
                        Assert.Inconclusive("Unable to create faulty archive for testing");
                    }
                }

                // Check only a single file is reported
                var logMessages = new List<LogEntry>();
                using (var rootscope = Library.Logging.Log.StartIsolatingScope(true))
                using (var scope = Library.Logging.Log.StartScope(logMessages.Add))
                // The zip module is built in, so it is always found
                using (var z0 = Library.DynamicLoader.CompressionLoader.GetModule(module, stream, Library.Interface.ArchiveMode.Read, opts)!)
                {
                    // Get files list
                    var files = z0.ListFiles(null);
                    Assert.That(1, Is.EqualTo(files.Length), "Expected only one file in the archive, but found multiple.");
                    Assert.That(logMessages.Any(x => x.Level == LogMessageType.Warning && x.Message.Contains("duplicate", StringComparison.OrdinalIgnoreCase)));
                }
            }
#endif
        }

    }
}
