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
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests how the listing of a Tahoe-LAFS folder is read. Each node is an array with the type and the details.
/// </summary>
[TestFixture]
[Category("Backend")]
public class TahoeListTests
{
    private sealed class StubHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
    }

    private static async Task<List<IFileEntry>> ListAsync(string body)
    {
        using var backend = new TahoeBackend("tahoe://example.invalid/uri/URI:DIR2:aaa:bbb/", new Dictionary<string, string?>(), new StubHandler(body));
        var entries = new List<IFileEntry>();
        await foreach (var entry in backend.ListAsync(CancellationToken.None))
            entries.Add(entry);
        return entries;
    }

    [Test]
    public async Task ReadsFilesAndFolders()
    {
        var entries = await ListAsync("""
            ["dirnode", {"rw_uri": "URI:DIR2:aaa:bbb", "verify_uri": "URI:DIR2-Verifier:x:y", "ro_uri": "URI:DIR2-RO:x:y", "mutable": true, "children": {
                "å.zip": ["filenode", {"ro_uri": "URI:CHK:x", "size": 5000000000, "mutable": false, "metadata": {"ctime": 1202777696.7564139, "mtime": 1202777696.7564139, "tahoe": {"linkcrtime": 1202777696.75, "linkmotime": 1202777697.5}}}],
                "sub": ["dirnode", {"rw_uri": "URI:DIR2:c:d", "children": {"inner": ["filenode", {"size": 1}]}}],
                "plain": ["filenode", {"size": 0, "metadata": {}}],
                "other": ["unknown", {"ro_uri": "x"}]
            }}]
            """);

        Assert.That(entries.Select(x => (x.Name, x.IsFolder)), Is.EqualTo(new[] { ("å.zip", false), ("sub", true), ("plain", false) }));
        Assert.That(entries.Where(x => !x.IsFolder).Select(x => x.Size), Is.EqualTo(new[] { 5000000000L, 0L }));
        Assert.That(entries[0].LastModification, Is.EqualTo(new DateTime(2008, 2, 12, 0, 54, 57, 500, DateTimeKind.Utc)));
    }

    [Test]
    public async Task ReadsAnEmptyFolder()
        => Assert.That(await ListAsync("""["dirnode", {"children": {}}]"""), Is.Empty);

    [TestCase("""["filenode", {"size": 1}]""")]
    [TestCase("""["dirnode"]""")]
    [TestCase("""{"children": {}}""")]
    [TestCase("null")]
    [TestCase("<html></html>")]
    [TestCase("")]
    public void AReplyThatIsNotAFolderIsRejected(string body)
        => Assert.That(async () => await ListAsync(body), Throws.Exception.Not.InstanceOf<NullReferenceException>());
}
