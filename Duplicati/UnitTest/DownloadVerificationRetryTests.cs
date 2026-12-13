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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.DynamicLoader;
using Duplicati.Library.Interface;
using Duplicati.Library.Localization;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A download that fails verification can be a transfer error, so it is tried again. Every
/// retry used to wait and download the same damaged file again, although a transfer error
/// does not give the same wrong content twice.
/// </summary>
public class DownloadVerificationRetryTests : BasicSetupHelper
{
    /// <summary>
    /// A destination that hands out wrong content for chosen downloads.
    /// </summary>
    private sealed class WrongContentBackend : NoFreeSpaceBackend
    {
        /// <summary>
        /// The number of downloads of each file
        /// </summary>
        public static readonly ConcurrentDictionary<string, int> Downloads = new();

        /// <summary>
        /// Gives the offset of the byte to change in a download, or -1 to leave it as it is;
        /// the arguments are the remote name and the number of the download of that file, from 1
        /// </summary>
        public static Func<string, int, long> ChangedByte = (_, _) => -1;

        public WrongContentBackend()
        {
        }

        public WrongContentBackend(string url, Dictionary<string, string?> options)
            : base(url, options)
        {
        }

        public override string ProtocolKey => "wrongcontent";

        public override Task<IQuotaInfo?> GetQuotaInfoAsync(CancellationToken cancelToken)
            => Task.FromResult<IQuotaInfo?>(new QuotaInfo(4_000_000_000_000, 4_000_000_000_000));

        public override async Task GetAsync(string remotename, string filename, CancellationToken cancellationToken)
        {
            await base.GetAsync(remotename, filename, cancellationToken).ConfigureAwait(false);

            var attempt = Downloads.AddOrUpdate(remotename, 1, (_, n) => n + 1);
            var offset = ChangedByte(remotename, attempt);
            if (offset < 0)
                return;

            await using var fs = new FileStream(filename, FileMode.Open, FileAccess.ReadWrite);
            fs.Position = offset;
            var b = fs.ReadByte();
            fs.Position = offset;
            fs.WriteByte((byte)(b ^ 0xFF));
        }
    }

    [SetUp]
    public void RegisterBackend()
    {
        NoFreeSpaceBackend.Folder = TARGETFOLDER;
        WrongContentBackend.Downloads.Clear();
        WrongContentBackend.ChangedByte = (_, _) => -1;
        BackendLoader.AddBackend(new WrongContentBackend());
    }

    [TearDown]
    public void ResetBackend()
    {
        WrongContentBackend.ChangedByte = (_, _) => -1;
    }

    /// <summary>
    /// Makes a backup and returns the name of its block volume.
    /// </summary>
    private async Task<string> MakeBackupAsync(Dictionary<string, string?> options)
    {
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "file.bin"), Enumerable.Range(0, 100_000).Select(x => (byte)(x * 7)).ToArray());

        using (var c = new Controller("wrongcontent://destination", options, null))
        {
            var results = await c.BackupAsync([DATAFOLDER]);
            Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
        }

        WrongContentBackend.Downloads.Clear();
        return Path.GetFileName(Directory.EnumerateFiles(TARGETFOLDER, "*.dblock.*").Single());
    }

    /// <summary>
    /// Verifies all remote files and returns the error, if the operation failed.
    /// </summary>
    private static async Task<(ITestResults? Results, Exception? Error)> VerifyAllAsync(Dictionary<string, string?> options)
    {
        // The tests look for words of the English messages, which a machine in another language would translate
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        using var c = new Controller("wrongcontent://destination", options, null);
        try
        {
            return (await c.TestAsync(100), null);
        }
        catch (Exception ex)
        {
            return (null, ex);
        }
    }

    [Test]
    [Category("Backend")]
    public async Task TheSameWrongContentTwiceIsNotTriedAgainAsync()
    {
        var options = TestOptions.Expand(new { no_encryption = true, backup_test_samples = 0, number_of_retries = 5, retry_delay = "30s" });
        var volume = await MakeBackupAsync(options);
        WrongContentBackend.ChangedByte = (name, _) => name == volume ? 100 : -1;

        var timer = Stopwatch.StartNew();
        var (results, error) = await VerifyAllAsync(options);
        timer.Stop();

        Assert.That(WrongContentBackend.Downloads[volume], Is.EqualTo(2), "The damaged file should be downloaded twice and no more");
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(25)), "There should be no wait before the second download");

        var reported = error?.ToString()
            ?? string.Join("\n", results!.Verifications.Where(x => x.Key == volume).SelectMany(x => x.Value).Select(x => x.Value))
            + string.Join("\n", results.Errors.Concat(results.Warnings));
        Assert.That(reported, Does.Contain("is damaged"), "The damaged file should be reported as damaged");
    }

    [Test]
    [Category("Backend")]
    public async Task WrongContentOnceIsTriedAgainAsync()
    {
        var options = TestOptions.Expand(new { no_encryption = true, backup_test_samples = 0, number_of_retries = 5, retry_delay = "30s" });
        var volume = await MakeBackupAsync(options);
        WrongContentBackend.ChangedByte = (name, attempt) => name == volume && attempt == 1 ? 100 : -1;

        var timer = Stopwatch.StartNew();
        var (results, error) = await VerifyAllAsync(options);
        timer.Stop();

        Assert.That(error, Is.Null, error?.ToString());
        Assert.That(WrongContentBackend.Downloads[volume], Is.EqualTo(2));
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(25)), "There should be no wait before the second download");
        Assert.That(results!.Verifications.Where(x => x.Key == volume).SelectMany(x => x.Value), Is.Empty);
        Assert.That(results.Errors, Is.Empty, string.Join("\n", results.Errors));
    }

    [Test]
    [Category("Backend")]
    public async Task DifferentWrongContentUsesAllRetriesAsync()
    {
        var options = TestOptions.Expand(new { no_encryption = true, backup_test_samples = 0, number_of_retries = 3, retry_delay = "30s" });
        var volume = await MakeBackupAsync(options);
        WrongContentBackend.ChangedByte = (name, attempt) => name == volume ? 100 + attempt : -1;

        var timer = Stopwatch.StartNew();
        var (results, error) = await VerifyAllAsync(options);
        timer.Stop();

        Assert.That(WrongContentBackend.Downloads[volume], Is.EqualTo(4), "Each attempt gave other content, so all retries should be used");
        Assert.That(timer.Elapsed, Is.LessThan(TimeSpan.FromSeconds(25)), "There should be no wait between the downloads");

        var reported = error?.ToString()
            ?? string.Join("\n", results!.Verifications.Where(x => x.Key == volume).SelectMany(x => x.Value).Select(x => x.Value))
            + string.Join("\n", results.Errors.Concat(results.Warnings));
        Assert.That(reported, Does.Not.Contain("is damaged"));
        Assert.That(reported, Does.Contain("Hash mismatch"));
    }
}
