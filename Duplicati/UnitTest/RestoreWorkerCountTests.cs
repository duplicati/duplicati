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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A restore cannot work without at least one of each kind of worker, so it must refuse to start
/// </summary>
[TestFixture]
[NonParallelizable]
public class RestoreWorkerCountTests : BasicSetupHelper
{
    [TestCase("restore-file-processors", 1)]
    [TestCase("restore-volume-downloaders", 1)]
    [TestCase("restore-volume-decryptors", 1)]
    [TestCase("restore-volume-decompressors", 1)]
    [TestCase("restore-channel-buffer-size", 0)]
    [Category("RestoreHandler")]
    public async Task ARestoreRefusesACountBelowThePublishedMinimum(string option, int minimum)
    {
        Assert.That(new Options([]).SupportedCommands.Single(x => x.Name == option).ValueRange?.Minimum, Is.EqualTo(minimum.ToString()));

        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        foreach (var value in new[] { minimum - 1, minimum - 2 })
        {
            var options = new Dictionary<string, string?>(TestOptions) { ["restore-path"] = RESTOREFOLDER, [option] = value.ToString() };
            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            var restore = Task.Run(async () => await c.RestoreAsync(["*"]));
            Assert.That(await Task.WhenAny(restore, Task.Delay(TimeSpan.FromSeconds(30))), Is.SameAs(restore), $"The restore did not end with {value}");
            Assert.CatchAsync<UserInformationException>(async () => await restore);
        }

        using (var c = new Controller("file://" + TARGETFOLDER, new Dictionary<string, string?>(TestOptions) { ["restore-path"] = RESTOREFOLDER, [option] = minimum.ToString() }, null))
            TestUtils.AssertResults(await c.RestoreAsync(["*"]));
        Assert.That(File.ReadAllText(Path.Combine(RESTOREFOLDER, "a.txt")), Is.EqualTo("a"));
    }
}
