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
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that --log-http-requests only logs the requests of the operation that asked for it
/// </summary>
[TestFixture]
public class NetworkTrafficLoggerTests
{
    /// <summary>
    /// A request that fails at once, which still writes the start and stop events
    /// </summary>
    private static async Task SendRequestAsync()
    {
        using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        try
        {
            using var response = await client.GetAsync("http://127.0.0.1:1/");
        }
        catch (HttpRequestException)
        {
        }
        catch (TaskCanceledException)
        {
        }
    }

    private static bool IsTraffic(LogEntry entry)
        => entry.Tag.Contains(nameof(NetworkTrafficLogger), StringComparison.Ordinal);

    [Test]
    public async Task RequestsOutsideTheOperationAreNotLoggedAsync()
    {
        var inside = new ConcurrentQueue<LogEntry>();
        var outside = new ConcurrentQueue<LogEntry>();
        var loggerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outsideDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // An operation that logs the requests, as the controller does for --log-http-requests
        var operation = Task.Run(async () =>
        {
            using (Log.StartIsolatingScope(true))
            using (Log.StartScope(inside.Enqueue))
            using (NetworkTrafficLogger.Start(true, -1))
            {
                await SendRequestAsync();
                loggerStarted.SetResult();
                await outsideDone.Task;
            }
        });

        await loggerStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Another operation, or the server itself, that did not ask for the requests to be logged
        try
        {
            await Task.Run(async () =>
            {
                using (Log.StartIsolatingScope(true))
                using (Log.StartScope(outside.Enqueue))
                    await SendRequestAsync();
            });
        }
        finally
        {
            outsideDone.SetResult();
            await operation.WaitAsync(TimeSpan.FromSeconds(30));
        }

        Assert.That(inside.Any(IsTraffic), Is.True, "The requests of the operation should be logged.");
        Assert.That(outside.Where(IsTraffic).Select(x => x.Id), Is.Empty, "The requests outside the operation should not be logged.");
    }
}
