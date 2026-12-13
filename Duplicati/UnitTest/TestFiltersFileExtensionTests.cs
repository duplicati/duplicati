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
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Duplicati.Library.Main;
using Duplicati.Library.Main.IPC;
using Duplicati.Library.Main.IPC.Dto;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// test-filters groups the files it counts by extension, so large files that should
    /// be excluded stand out
    /// </summary>
    public class TestFiltersFileExtensionTests : BasicSetupHelper
    {
        [TestCase("report.ETL", ".etl")]
        [TestCase("archive.tar.gz", ".gz")]
        [TestCase(".bashrc", "")]
        [TestCase("README", "")]
        [TestCase("trailing.", "")]
        public void TheExtensionIsTheLowerCaseSuffixAfterTheLastDot(string name, string expected)
        {
            Assert.AreEqual(expected, TestFilterResults.GetExtension(Path.Combine("folder.d", name)));
        }

        [Test]
        public void TheTotalsAreGroupedByExtensionLargestFirst()
        {
            var results = new TestFilterResults();
            results.AddFileExtension("a.txt", 10);
            results.AddFileExtension("b.ETL", 1000);
            results.AddFileExtension("c.etl", 2000);
            results.AddFileExtension("unreadable.txt", -1);

            var extensions = results.FileExtensions.ToList();

            Assert.AreEqual(2, extensions.Count);
            Assert.AreEqual((".etl", 2L, 3000L), (extensions[0].Extension, extensions[0].FileCount, extensions[0].FileSize));
            Assert.AreEqual((".txt", 2L, 10L), (extensions[1].Extension, extensions[1].FileCount, extensions[1].FileSize), "A file without a size is counted, but adds no size");
        }

        /// <summary>
        /// The command line runs the operation in another process, so the totals must survive the RPC
        /// </summary>
        [Test]
        public void TheTotalsSurviveTheRpcSerialization()
        {
            var results = new TestFilterResults();
            results.AddFileExtension("b.etl", 1000);
            results.AddFileExtension("README", 5);

            var json = JsonSerializer.Serialize(TestFilterResultsDto.FromResults(results), RpcJsonOptions.Options);
            // The JSON was just serialized from a non-null DTO
            var wrapper = new TestFilterResultsWrapper(JsonSerializer.Deserialize<TestFilterResultsDto>(json, RpcJsonOptions.Options)!);

            CollectionAssert.AreEqual(
                new[] { (".etl", 1L, 1000L), ("", 1L, 5L) },
                wrapper.FileExtensions.Select(x => (x.Extension, x.FileCount, x.FileSize)).ToArray());
        }

        [Test]
        [Category("Targeted")]
        public void TestFiltersListsTheLargestFileTypes()
        {
            var source = Path.Combine(DATAFOLDER, "src");
            Directory.CreateDirectory(source);
            for (var i = 0; i < 3; i++)
                File.WriteAllBytes(Path.Combine(source, $"trace{i}.ETL"), new byte[1000]);
            File.WriteAllBytes(Path.Combine(source, "notes.txt"), new byte[20]);
            File.WriteAllBytes(Path.Combine(source, "README"), new byte[5]);
            File.WriteAllBytes(Path.Combine(source, ".bashrc"), new byte[5]);

            var sb = new StringBuilder();
            var err = new StringBuilder();
            int exit;
            using (var sw = new StringWriter(sb))
            using (var ew = new StringWriter(err))
                exit = Duplicati.CommandLine.Program.RunCommandLine(sw, ew, _ => { }, new[] { "test-filters", source });

            var output = sb.ToString();
            Assert.AreEqual(0, exit, output + Environment.NewLine + err);

            var lines = output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).ToList();
            var header = lines.IndexOf("Largest file types:");
            Assert.GreaterOrEqual(header, 0, output);
            Assert.AreEqual(3, lines.Count - header - 1, output);
            StringAssert.StartsWith("  .etl ", lines[header + 1], output);
            StringAssert.Contains(" 3 files (", lines[header + 1], output);
            StringAssert.StartsWith("  .txt ", lines[header + 2], output);
            StringAssert.StartsWith("  (no extension) 2 files (", lines[header + 3], output);
        }
    }
}
