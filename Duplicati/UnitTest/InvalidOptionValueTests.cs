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
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A value that cannot be read stops the operation. The message tells which option it is for,
/// and is one for the user, so it is shown without a stack trace.
/// </summary>
[TestFixture]
public class InvalidOptionValueTests : BasicSetupHelper
{
    private static readonly Dictionary<string, Func<Options, object?>> Readers = new()
    {
        ["dblock-size"] = x => x.VolumeSize,
        ["blocksize"] = x => x.Blocksize,
        ["small-file-size"] = x => x.SmallFileSize,
        ["skip-files-larger-than"] = x => x.SkipFilesLargerThan,
        ["skip-files-smaller-than"] = x => x.SkipFilesSmallerThan,
        ["keep-size"] = x => x.KeepSize,
        ["quota-size"] = x => x.QuotaSize,
        ["max-upload-per-run"] = x => x.MaxUploadPerRun,
        ["throttle-upload"] = x => x.MaxUploadPrSecond,
        ["restore-cache-max"] = x => x.RestoreCacheMax,
        ["time"] = x => x.Time,
        ["keep-time"] = x => x.KeepTime,
        ["log-retention"] = x => x.LogRetention,
        ["skip-files-modified-before"] = x => x.SkipFilesModifiedBefore,
        ["skip-files-modified-after"] = x => x.HasMovingModifiedTimeLimit,
        ["remote-file-lock-duration"] = x => x.RemoteFileLockDuration,
        ["retry-delay"] = x => x.RetryDelay,
        ["read-write-timeout"] = x => x.ReadWriteTimeout,
        ["auto-compact-interval"] = x => x.AutoCompactInterval,
        ["retention-policy"] = x => x.RetentionPolicy,
        ["backup-test-percentage"] = x => x.BackupTestPercentage,
        ["restore-cache-evict"] = x => x.RestoreCacheEvict,
    };

    private static IEnumerable<string> OptionNames => Readers.Keys;

    [TestCaseSource(nameof(OptionNames))]
    [Category("Options")]
    public void TheErrorNamesTheOptionAndTheValue(string option)
    {
        var options = new Options(new Dictionary<string, string?> { [option] = option == "retention-policy" ? "foo:1D" : "foo" });
        var ex = Assert.Throws<UserInformationException>(() => Readers[option](options));
        Assert.That(ex!.HelpID, Is.EqualTo("InvalidOptionValue"));
        Assert.That(ex.Message, Does.Contain("--" + option).And.Contain("\"foo\""));
    }

    [TestCaseSource(nameof(OptionNames))]
    [Category("Options")]
    public void AnEmptyValueIsTheDefault(string option)
        => Assert.That(Readers[option](new Options(new Dictionary<string, string?> { [option] = "" })), Is.EqualTo(Readers[option](new Options([]))).Using<object>((a, b) => a is DateTime x && b is DateTime y ? (x - y).Duration() < TimeSpan.FromMinutes(1) : Equals(a, b) || a is ICollection<Options.RetentionPolicyValue> { Count: 0 }));

    [TestCase("9999999TB")]
    [TestCase("9223372036854775807kb")]
    [Category("Options")]
    public void ASizeThatIsTooLargeIsNotRead(string value)
    {
        // The result was wrapped around, so it could be any size, also a negative one
        Assert.Throws<Exception>(() => Sizeparser.ParseSize(value));
        Assert.Throws<UserInformationException>(() => _ = new Options(new Dictionary<string, string?> { ["quota-size"] = value }).QuotaSize);
    }

    [Test]
    [Category("Options")]
    public void TheLargestSizeIsRead()
        => Assert.That(Sizeparser.ParseSize("9223372036854775807b"), Is.EqualTo(long.MaxValue));

    [Test]
    [Category("Targeted")]
    public async Task AVersionToCompareThatIsNoVersionIsExplained()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        File.WriteAllText(Path.Combine(DATAFOLDER, "b.txt"), "b");
        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        using var compare = new Controller("file://" + TARGETFOLDER, TestOptions, null);
        var ex = Assert.ThrowsAsync<UserInformationException>(async () => await compare.ListChangesAsync("foo", "0"));
        Assert.That(ex!.Message, Does.Contain("\"foo\""));
    }
}
