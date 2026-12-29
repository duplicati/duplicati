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
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using COSXML;
using COSXML.Model.Bucket;
using COSXML.Model.Tag;
using Duplicati.Library.Backend.TencentCOS;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Backend")]
public class TencentCosListTests
{
    private sealed class TestCOS(string url, Dictionary<string, string?> options, CosXml cosXml) : COS(url, options)
    {
        internal override CosXml GetCosXml() => cosXml;
    }

    public class FakeCosXmlProxy : DispatchProxy
    {
        private string[] _keys = [];
        private bool _ignoreDelimiter;

        public List<Dictionary<string, string>> CapturedQueries { get; } = [];

        public static (CosXml Client, FakeCosXmlProxy Proxy) Create(string[] keys, bool ignoreDelimiter = false)
        {
            var client = Create<CosXml, FakeCosXmlProxy>();
            var proxy = (FakeCosXmlProxy)(object)client;
            proxy._keys = keys;
            proxy._ignoreDelimiter = ignoreDelimiter;
            return (client, proxy);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(CosXml.GetBucket) && args is [GetBucketRequest request, Delegate success, _])
            {
                var query = request.GetRequestParamters()
                    .ToDictionary(kv => kv.Key, kv => Uri.UnescapeDataString(kv.Value), StringComparer.Ordinal);
                CapturedQueries.Add(query);

                query.TryGetValue("prefix", out var prefix);
                query.TryGetValue("delimiter", out var delimiter);
                prefix ??= string.Empty;

                var contents = new List<ListBucket.Contents>();
                foreach (var key in _keys)
                {
                    if (prefix.Length > 0 && !key.StartsWith(prefix, StringComparison.Ordinal))
                        continue;

                    if (!_ignoreDelimiter && !string.IsNullOrEmpty(delimiter))
                    {
                        var rest = key.Substring(prefix.Length);
                        if (rest.Contains(delimiter, StringComparison.Ordinal))
                            continue;
                    }

                    contents.Add(new ListBucket.Contents
                    {
                        key = key,
                        size = 42,
                        lastModified = "2026-01-02T03:04:05.000Z"
                    });
                }

                var result = new GetBucketResult
                {
                    listBucket = new ListBucket
                    {
                        isTruncated = false,
                        contentsList = contents
                    }
                };
                success.DynamicInvoke(result);
                return null;
            }

            throw new NotSupportedException($"Unexpected call: {targetMethod?.Name}");
        }
    }

    private static Dictionary<string, string?> DefaultOptions() => new()
    {
        ["cos-app-id"] = "1",
        ["cos-bucket"] = "mybucket-1",
        ["cos-region"] = "ap-guangzhou",
        ["cos-secret-id"] = "mysecretid",
        ["cos-secret-key"] = "mysecretkey"
    };

    [Test]
    public async Task ListAsync_WithFolder_SetsDelimiterAndReturnsOnlyDirectChildren()
    {
        var (client, proxy) = FakeCosXmlProxy.Create(["backup/", "backup/a", "backup/sub/c", "backup2/b"]);
        using var backend = new TestCOS("cos://backup", DefaultOptions(), client);

        var files = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            files.Add(entry.Name);

        Assert.That(proxy.CapturedQueries, Has.Count.EqualTo(1));
        Assert.That(proxy.CapturedQueries[0].GetValueOrDefault("prefix"), Is.EqualTo("backup/"));
        Assert.That(proxy.CapturedQueries[0].GetValueOrDefault("delimiter"), Is.EqualTo("/"));
        Assert.That(files, Is.EqualTo(new[] { "a" }));
    }

    [Test]
    public async Task ListAsync_AtBucketRoot_SetsDelimiterAndReturnsOnlyRootFiles()
    {
        var (client, proxy) = FakeCosXmlProxy.Create(["a", "backup/b"]);
        using var backend = new TestCOS("cos://", DefaultOptions(), client);

        var files = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            files.Add(entry.Name);

        Assert.That(proxy.CapturedQueries, Has.Count.EqualTo(1));
        Assert.That(proxy.CapturedQueries[0].ContainsKey("prefix"), Is.False);
        Assert.That(proxy.CapturedQueries[0].GetValueOrDefault("delimiter"), Is.EqualTo("/"));
        Assert.That(files, Is.EqualTo(new[] { "a" }));
    }

    [Test]
    public async Task ListAsync_FiltersNestedAndFolderPlaceholderKeysEvenIfServerIgnoresDelimiter()
    {
        var (client, _) = FakeCosXmlProxy.Create(["backup/", "backup/a", "backup/sub/c", "other/d"], ignoreDelimiter: true);
        using var backend = new TestCOS("cos://backup", DefaultOptions(), client);

        var files = new List<string>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            files.Add(entry.Name);

        Assert.That(files, Is.EqualTo(new[] { "a" }));
    }
}
