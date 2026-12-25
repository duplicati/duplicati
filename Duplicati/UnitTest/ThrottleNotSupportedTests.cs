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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The speed limits only work for backends that transfer streams, so the user is told when a
/// limit is set for one that does not. The file backend does not when it moves the files.
/// </summary>
public class ThrottleNotSupportedTests : BasicSetupHelper
{
    [Test]
    [Category("Targeted")]
    [TestCase("--use-move-for-put --throttle-upload=100MB", 1)]
    [TestCase("--use-move-for-put --throttle-download=100MB", 1)]
    [TestCase("--use-move-for-put --throttle-upload=100MB --throttle-download=100MB", 1)]
    [TestCase("--use-move-for-put", 0)]
    [TestCase("--throttle-upload=100MB --throttle-download=100MB", 0)]
    [TestCase("--use-move-for-put --throttle-upload=100MB --throttle-disabled", 0)]
    [TestCase("--use-move-for-put --throttle-upload=100MB --disable-streaming-transfers", 0)] // the help says that the limits are ignored
    public async Task ALimitThatIsNotAppliedIsReportedOnceAsync(string arguments, int expected)
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
        var options = TestOptions;
        options["backup-test-samples"] = "1";
        foreach (var argument in arguments.Split(' '))
        {
            var parts = argument.TrimStart('-').Split('=');
            options[parts[0]] = parts.Length > 1 ? parts[1] : "true";
        }

        // The backup uploads several files, and downloads some of them again to test them
        using var c = new Library.Main.Controller("file://" + TARGETFOLDER, options, null);
        var results = await c.BackupAsync([DATAFOLDER]);
        Assert.That(results.Errors, Is.Empty);
        Assert.That(results.Warnings.Count(x => x.Contains("ThrottleNotSupported")), Is.EqualTo(expected), string.Join("\n", results.Warnings));
        Assert.That(results.Warnings.Count(), Is.EqualTo(expected), string.Join("\n", results.Warnings));
    }
}
