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
using System.IO;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using static Duplicati.UnitTest.DuplicatiBackendTestServer;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("DuplicatiBackend")]
public class DuplicatiBackendGetFileTests
{
    private string _tempDir = null!;

    [SetUp]
    public void SetUp()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"duplicati-getfile-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, true);
    }

    [Test]
    public async Task GetAsync_ByFilename_TruncatesLongerExistingFileAndClosesStreamBeforeReturning()
    {
        var server = new FakeServer()
            .On("/credentials", HttpStatusCode.OK, GatewayCredentials, "application/json")
            .On("/get/short.bin", HttpStatusCode.OK, "SHORT");

        using var backend = CreateBackend(server);
        var localPath = Path.Combine(_tempDir, "target.bin");
        await File.WriteAllTextAsync(localPath, new string('X', 200));

        await backend.GetAsync("short.bin", localPath, CancellationToken.None);

        // Immediate read and exclusive open must succeed (no leaked FileStream handle) and file must be truncated
        using (var exclusive = new FileStream(localPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.AreEqual(5, exclusive.Length);
        }
        Assert.AreEqual("SHORT", await File.ReadAllTextAsync(localPath));
    }

    [Test]
    public async Task GetAsync_ByFilename_ClosesStreamOnFailureAndCancellation()
    {
        var errorServer = new FakeServer()
            .On("/credentials", HttpStatusCode.OK, GatewayCredentials, "application/json")
            .On("/get/missing.bin", HttpStatusCode.NotFound, "not found")
            .On("/get/cancel.bin", HttpStatusCode.OK, "PAYLOAD");

        using var backend = CreateBackend(errorServer);
        var errorPath = Path.Combine(_tempDir, "error.bin");
        Assert.ThrowsAsync<Duplicati.Library.Interface.FileMissingException>(
            async () => await backend.GetAsync("missing.bin", errorPath, CancellationToken.None));

        // File must not remain locked after failed download
        using (new FileStream(errorPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }

        var cancelPath = Path.Combine(_tempDir, "cancel.bin");
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.CatchAsync<OperationCanceledException>(
            async () => await backend.GetAsync("cancel.bin", cancelPath, cts.Token));

        using (new FileStream(cancelPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Test]
    public async Task GetAsync_ByStream_LeavesCallerStreamOpen()
    {
        var server = new FakeServer()
            .On("/credentials", HttpStatusCode.OK, GatewayCredentials, "application/json")
            .On("/get/data.bin", HttpStatusCode.OK, "PAYLOAD");

        using var backend = CreateBackend(server);
        using var ms = new MemoryStream();
        await backend.GetAsync("data.bin", ms, CancellationToken.None);

        Assert.IsTrue(ms.CanRead && ms.CanWrite, "Caller-owned stream must remain open.");
        Assert.AreEqual("PAYLOAD", Encoding.UTF8.GetString(ms.ToArray()));
    }
}
