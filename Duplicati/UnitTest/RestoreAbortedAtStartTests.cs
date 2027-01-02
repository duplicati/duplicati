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
using System.Threading;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation.Restore;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The processes of a restore start at the same time. When the restore was aborted while the
/// block manager or the volume manager was still starting, the other processes were left waiting
/// for it, and the restore never ended.
/// </summary>
public class RestoreAbortedAtStartTests : BasicSetupHelper
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static RestoreResults AbortedResults()
    {
        var results = new RestoreResults();
        results.TaskControl.Terminate();
        return results;
    }

    /// <summary>
    /// Waits for a task that is expected to end with a failure
    /// </summary>
    private static async Task AssertEndsWithAsync<TException>(Task task, string message)
        where TException : Exception
    {
        Assert.That(await Task.WhenAny(task, Task.Delay(Timeout)), Is.SameAs(task), message);
        Assert.That(async () => await task, Throws.InstanceOf<TException>(), message);
    }

    [Test]
    [Category("Targeted")]
    public async Task AFileProcessorIsReleasedWhenTheBlockManagerIsAbortedAtStartAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        using (var c = new Controller("file://" + TARGETFOLDER, TestOptions, null))
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

        await using var db = await LocalRestoreDatabase.CreateAsync(DBFILE, null, CancellationToken.None);
        await db.PrepareRestoreFilelistAsync(DateTime.UtcNow, null, null, false, CancellationToken.None);

        var options = new Options(new Dictionary<string, string?>());
        var request = ChannelManager.CreateChannel<BlockRequest>(buffersize: 1);
        var response = ChannelManager.CreateChannel<Task<DataBlock>>(buffersize: 1);

        // A file processor that has sent more requests than fit in the buffer, and one that waits for a block
        var writes = Enumerable.Range(0, 3)
            .Select(i => request.WriteAsync(new BlockRequest(i, 0, "a", 1, 1, BlockRequestType.Download)))
            .ToArray();
        var read = response.ReadAsync();

        var manager = BlockManager.RunAsync(new Channels(options), db, [request], [response], options, AbortedResults(), new DeadlockTimer((int)TimeSpan.FromMinutes(5).TotalMilliseconds));

        await AssertEndsWithAsync<OperationCanceledException>(manager, "The block manager is cancelled");
        await AssertEndsWithAsync<RetiredException>(read, "The file processor that waits for a block is released");
        await AssertEndsWithAsync<RetiredException>(writes[^1], "The file processor that sends a request is released");
    }

    [Test]
    [Category("Targeted")]
    public async Task ABlockHandlerIsReleasedWhenTheVolumeManagerIsAbortedAtStartAsync()
    {
        var options = new Options(new Dictionary<string, string?> { ["restore-channel-buffer-size"] = "1" });
        var channels = new Channels(options);

        // The block handlers have requested more blocks than fit in the buffer
        var writes = Enumerable.Range(0, 3)
            .Select(i => channels.VolumeRequest.WriteAsync(new BlockRequest(i, 0, "a", 1, 1, BlockRequestType.Download)))
            .ToArray();

        var manager = VolumeManager.RunAsync(channels, options, AbortedResults());

        await AssertEndsWithAsync<OperationCanceledException>(manager, "The volume manager is cancelled");
        await AssertEndsWithAsync<RetiredException>(writes[^1], "The block handler that sends a request is released");
    }
}
