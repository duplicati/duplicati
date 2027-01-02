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
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend.Storj;
using Duplicati.Library.Utility;
using Duplicati.Library.Utility.Options;
using NUnit.Framework;
using uplink.NET.Interfaces;
using uplink.NET.Models;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Listing a folder has to return the files of that folder only. The service is asked for a
/// flat listing, and what it returns is filtered the way a flat listing would be: subfolders,
/// nested keys and the folder itself are not files of the folder. The services are
/// answered in memory so that the native library is not loaded.
/// </summary>
[TestFixture]
public class StorjListTests
{
    /// <summary>
    /// Answers the calls made on a uplink.NET service interface, with their arguments
    /// </summary>
    public class ServiceProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => Handler(targetMethod!, args);
    }

    private static T CreateService<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        var service = DispatchProxy.Create<T, ServiceProxy>();
        ((ServiceProxy)(object)service).Handler = handler;
        return service;
    }

    private static uplink.NET.Models.Object CreateObject(string key, bool isPrefix)
        => new()
        {
            Key = key,
            IsPrefix = isPrefix,
            CustomMetadata = new CustomMetadata(),
            SystemMetadata = new SystemMetadata { ContentLength = 10 }
        };

    /// <summary>
    /// Lists with a backend on a fake object service that holds the given objects, and returns
    /// the names listed, and the options the service was asked to list with
    /// </summary>
    private static async Task<(List<string> Names, ListObjectsOptions Options)> ListAsync(string? folder, params uplink.NET.Models.Object[] objects)
    {
        var bucket = (Bucket)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Bucket));
        var bucketService = CreateService<IBucketService>((m, _) => m.Name == nameof(IBucketService.EnsureBucketAsync)
            ? Task.FromResult(bucket)
            : throw new NotSupportedException(m.Name));

        ListObjectsOptions? options = null;
        var objectService = CreateService<IObjectService>((m, args) =>
        {
            if (m.Name != nameof(IObjectService.ListObjectsAsync))
                throw new NotSupportedException(m.Name);

            options = (ListObjectsOptions)args![1]!;
            var list = new ObjectList();
            foreach (var obj in objects)
                list.Items.Add(obj);
            return Task.FromResult(list);
        });

        var timeout = TimeSpan.FromSeconds(30);
        using var backend = new Storj(bucketService, objectService, new TimeoutOptionsHelper.Timeouts(timeout, timeout, timeout, TimeSpan.FromMinutes(10)), folder);

        var names = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None).ConfigureAwait(false))
            names.Add(entry.Name);

        return (names, options!);
    }

    [Test]
    public async Task AListIsFlat()
    {
        var (_, options) = await ListAsync("backup");

        Assert.That(options.Recursive, Is.False);
        Assert.That(options.Prefix, Is.EqualTo("backup/"));
    }

    [Test]
    public async Task ASubfolderIsNotAFile()
    {
        var (names, _) = await ListAsync("backup",
            CreateObject("backup/a.zip", false),
            CreateObject("backup/sub/", true),
            CreateObject("backup/b.zip", false));

        Assert.That(names, Is.EqualTo(new[] { "a.zip", "b.zip" }));
    }

    [Test]
    public async Task ANestedObjectIsNotAFileOfTheFolder()
    {
        var (names, _) = await ListAsync("backup",
            CreateObject("backup/a.zip", false),
            CreateObject("backup/sub/c.zip", false));

        Assert.That(names, Is.EqualTo(new[] { "a.zip" }));
    }

    [Test]
    public async Task TheFolderItselfIsNotAFile()
    {
        var (names, _) = await ListAsync("backup",
            CreateObject("backup/", false),
            CreateObject("backup/a.zip", false));

        Assert.That(names, Is.EqualTo(new[] { "a.zip" }));
    }

    [Test]
    public async Task ThePrefixIsOnlyStrippedFromTheStart()
    {
        var (names, _) = await ListAsync("backup", CreateObject("backup/backup/", false), CreateObject("backup/my-backup/x", false), CreateObject("backup/my-backup.zip", false));

        Assert.That(names, Is.EqualTo(new[] { "my-backup.zip" }));
    }

    [Test]
    public async Task TheBucketRootListsItsFiles()
    {
        var (names, options) = await ListAsync(null,
            CreateObject("a.zip", false),
            CreateObject("sub/", true),
            CreateObject("sub/c.zip", false));

        Assert.That(options.Recursive, Is.False);
        Assert.That(names, Is.EqualTo(new[] { "a.zip" }));
    }
}
