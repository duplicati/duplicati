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
using System.Reflection;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Server;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that a task gets its share of the server's speed limits when tasks run together
/// </summary>
[TestFixture]
[Category("Targeted")]
public class ThrottleShareTests
{
    /// <summary>
    /// A controller that records the speed limits it gets
    /// </summary>
    public class ThrottleController : DispatchProxy
    {
        public List<(long Upload, long Download)> Speeds { get; } = new();

        /// <summary>
        /// Whether the controller takes the server's shared limits, as one in the server's process
        /// </summary>
        public bool Shares { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IController.SetThrottleSpeedsAsync))
                Speeds.Add(((long)args![0]!, (long)args[1]!));
            if (targetMethod.Name == nameof(IController.ShareThrottle))
                return Shares;
            if (targetMethod.ReturnType == typeof(Task))
                return Task.CompletedTask;
            return targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null;
        }

        public static (IController Controller, ThrottleController Recorder) Create(bool shares = false)
        {
            var proxy = Create<IController, ThrottleController>();
            ((ThrottleController)(object)proxy).Shares = shares;
            return (proxy, (ThrottleController)(object)proxy);
        }
    }

    [TestCase(1, 10240L, 4096L)]
    [TestCase(2, 5120L, 2048L)]
    [TestCase(3, 3413L, 1365L)]
    public async Task EachTaskGetsItsShareOfTheServerLimitsAsync(int shares, long upload, long download)
    {
        var task = Runner.CreateCustomTask(_ => { });
        var (controller, recorder) = ThrottleController.Create();
        task.SetController(controller);
        task.ThrottleShares = shares;

        await task.UpdateThrottleSpeedsAsync("10KB", "4KB");

        Assert.That(recorder.Speeds, Is.EqualTo(new[] { (upload, download) }));
    }

    [Test]
    public async Task AControllerThatSharesTheServerLimitsGetsNoPartOfThemAsync()
    {
        var task = Runner.CreateCustomTask(_ => { });
        var (controller, recorder) = ThrottleController.Create(shares: true);
        try
        {
            task.SetController(controller);
            task.ThrottleShares = 2;

            await task.UpdateThrottleSpeedsAsync("10KB", "4KB");

            Assert.Multiple(() =>
            {
                Assert.That(recorder.Speeds, Is.EqualTo(new[] { (0L, 0L) }), "The controller should not get a part of the server limits, as it takes them from the shared ones.");
                Assert.That(Runner.ServerUploadThrottle.Limit, Is.EqualTo(10240), "The shared upload limit should be the whole server limit.");
                Assert.That(Runner.ServerDownloadThrottle.Limit, Is.EqualTo(4096), "The shared download limit should be the whole server limit.");
            });
        }
        finally
        {
            Runner.ServerUploadThrottle.Limit = 0;
            Runner.ServerDownloadThrottle.Limit = 0;
        }
    }

    [Test]
    public async Task WithoutServerLimitsTheTasksAreNotLimitedAsync()
    {
        var task = Runner.CreateCustomTask(_ => { });
        var (controller, recorder) = ThrottleController.Create();
        task.SetController(controller);
        task.ThrottleShares = 2;

        await task.UpdateThrottleSpeedsAsync(null, "");

        Assert.That(recorder.Speeds, Is.EqualTo(new[] { (0L, 0L) }), "No limit should stay no limit.");
    }

    [Test]
    public void TheSharesAreAtLeastOne()
    {
        var task = Runner.CreateCustomTask(_ => { });

        task.ThrottleShares = 0;

        Assert.That(task.ThrottleShares, Is.EqualTo(1));
    }
}
