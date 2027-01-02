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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation.Backup;
using Duplicati.Library.Main.Operation.Common;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The metadata of a file is processed next to its data. When the data failed, nothing waited for
/// the metadata any more, so if that failed too, as it does when the backup is aborted, the server
/// logged an unobserved exception some time later.
/// </summary>
[TestFixture]
[NonParallelizable]
public class UnobservedMetadataTaskTests
{
    /// <summary>
    /// A file that runs an action when it is opened, made as a proxy so it does not name the members of the interface
    /// </summary>
    public class FileProxy : DispatchProxy
    {
        private Func<Task<Stream>> _open = null!;

        public static ISourceProviderEntry Create(Func<Task<Stream>> open)
        {
            var proxy = Create<ISourceProviderEntry, FileProxy>();
            ((FileProxy)(object)proxy)._open = open;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => targetMethod!.Name switch
            {
                "get_Path" => Path.Combine(Path.GetTempPath(), "file.txt"),
                "OpenRead" => _open(),
                _ => targetMethod.ReturnType.IsValueType ? Activator.CreateInstance(targetMethod.ReturnType) : null
            };
    }

    /// <summary>
    /// Processes one file, whose data and metadata both fail. This is a method of its own, so
    /// nothing keeps the tasks alive when it has returned.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task ProcessFileAsync(bool canOpen)
    {
        var options = new Options(new Dictionary<string, string?>());
        var channels = new Channels();
        using var taskControl = new TaskControl();

        var file = FileProxy.Create(async () =>
        {
            // What an abort does: the process that reads the blocks ends, and its channel with it
            if (canOpen)
                await channels.StreamBlock.RetireAsync(true);
            return canOpen ? new MemoryStream([1]) : throw new IOException("The file cannot be opened");
        });

        var process = FileBlockProcessor.RunAsync(channels, options, null!, null!, taskControl);
        await channels.AcceptedChangedFile.WriteAsync(new MetadataPreProcess.FileEntry
        {
            Entry = file,
            OldId = -1,
            MetaHashAndSize = Library.Main.Utility.WrapMetadata(new Dictionary<string, string?>(), options),
            MetadataChanged = true
        });
        await channels.AcceptedChangedFile.RetireAsync(false);
        await process.WaitAsync(TimeSpan.FromSeconds(30));
        await channels.StreamBlock.RetireAsync(true);
    }

    [TestCase(true)]
    [TestCase(false)]
    [Category("Targeted")]
    public async Task FailedMetadataIsNotLeftUnobservedAsync(bool canOpen)
    {
        var unobserved = new ConcurrentQueue<Exception>();
        void Record(object? sender, UnobservedTaskExceptionEventArgs e) => unobserved.Enqueue(e.Exception);

        TaskScheduler.UnobservedTaskException += Record;
        try
        {
            await ProcessFileAsync(canOpen);

            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(50);
                GC.Collect();
                GC.WaitForPendingFinalizers();
            }
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= Record;
        }

        // Other tests may have left tasks behind, so only the metadata is looked at
        Assert.That(unobserved.Select(x => x.ToString()).Where(x => x.Contains(nameof(MetadataPreProcess))), Is.Empty);
    }
}
