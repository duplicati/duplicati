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
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using Duplicati.CommandLine.ServerUtil;
using Duplicati.CommandLine.ServerUtil.Commands;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;
using CollectionAssert = NUnit.Framework.Legacy.CollectionAssert;
using StringAssert = NUnit.Framework.Legacy.StringAssert;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The export-log command of ServerUtil, which reads a whole log from a stand-in for the server
/// </summary>
[TestFixture]
[Category("ServerUtil")]
public class ServerUtilExportLogTests
{
    /// <summary>
    /// Serves a log the way the server pages it: the entries before the offset, newest first,
    /// with 10 to 500 entries a page
    /// </summary>
    private sealed class StubServer : HttpMessageHandler
    {
        private readonly string m_path;
        private readonly string m_field;
        private readonly List<(long Value, string Message)> m_entries;

        /// <summary>
        /// The number of pages asked for
        /// </summary>
        public int Requests { get; private set; }

        public StubServer(string path, string field, IEnumerable<(long Value, string Message)> entries)
        {
            m_path = path;
            m_field = field;
            m_entries = entries.ToList();
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method != HttpMethod.Get || request.RequestUri!.AbsolutePath != m_path)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));

            Requests++;
            var query = HttpUtility.ParseQueryString(request.RequestUri.Query);
            var pageSize = Math.Max(10, Math.Min(500, long.Parse(query["pagesize"] ?? "100")));
            var offset = query["offset"] == null ? (long?)null : long.Parse(query["offset"]!);

            // The order of entries with the same value is not defined, so it changes from page to page
            var page = m_entries
                .Where(x => offset == null || x.Value < offset)
                .OrderByDescending(x => x.Value)
                .ThenBy(x => (x.Message + Requests).GetHashCode())
                .Take((int)pageSize)
                .Select(x => new Dictionary<string, object> { [m_field] = x.Value, ["Message"] = x.Message });

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(page), Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>
    /// Reads a whole log from the stand-in server
    /// </summary>
    private static async Task<(List<string> Messages, List<string> Warnings)> ReadAsync(StubServer server, ExportLog.LogKind kind, string? backupId)
    {
        var connection = new Connection(new HttpClient(server) { BaseAddress = new Uri("http://localhost:8200/api/v1/") });
        var warnings = new List<string>();
        var entries = await ExportLog.ReadAllAsync(connection, kind, backupId, warnings.Add, CancellationToken.None);
        return (entries.Select(x => x.GetProperty("Message").GetString()!).ToList(), warnings);
    }

    [Test]
    public async Task AJobLogIsReadPastTheFirstPage()
    {
        var entries = Enumerable.Range(1, 1234).Select(i => ((long)i, $"run {i}")).ToList();
        var server = new StubServer("/api/v1/backup/3/log", "ID", entries);

        var (messages, warnings) = await ReadAsync(server, ExportLog.LogKind.Job, "3");

        CollectionAssert.AreEqual(entries.OrderByDescending(x => x.Item1).Select(x => x.Item2).ToList(), messages);
        Assert.AreEqual(3, server.Requests);
        CollectionAssert.IsEmpty(warnings);
    }

    [Test]
    public async Task ARemoteLogOfAnExactNumberOfPagesEndsWithAnEmptyPage()
    {
        var entries = Enumerable.Range(1, 1000).Select(i => ((long)i, $"put {i}")).ToList();
        var server = new StubServer("/api/v1/backup/3/remotelog", "ID", entries);

        var (messages, _) = await ReadAsync(server, ExportLog.LogKind.Remote, "3");

        Assert.AreEqual(1000, messages.Count);
        Assert.AreEqual(1000, messages.Distinct().Count());
        Assert.AreEqual(3, server.Requests);
    }

    [Test]
    public async Task StoredEntriesOfTheSameSecondAtTheEndOfAPageAreAllExported()
    {
        // 700 entries, one second apart, except 40 that share a second across the end of the first page
        var entries = new List<(long, string)>();
        for (var i = 0; i < 700; i++)
            entries.Add((i >= 480 && i < 520 ? 1_000_480 : 1_000_000 + i, $"warning {i}"));
        entries = entries.Select(x => (2_000_000 - x.Item1, x.Item2)).ToList();
        var server = new StubServer("/api/v1/logdata/log", "Timestamp", entries);

        var (messages, warnings) = await ReadAsync(server, ExportLog.LogKind.Stored, null);

        CollectionAssert.AreEquivalent(entries.Select(x => x.Item2).ToList(), messages);
        CollectionAssert.AreEqual(entries.OrderByDescending(x => x.Item1).Select(x => x.Item1).ToList(),
            messages.Select(m => entries.Single(x => x.Item2 == m).Item1).ToList(), "The entries must stay newest first");
        CollectionAssert.IsEmpty(warnings);
    }

    [Test]
    public async Task AFullPageOfOneSecondIsReportedAndTheOlderEntriesFollow()
    {
        var entries = Enumerable.Range(0, 600).Select(i => (5_000L, $"same second {i}"))
            .Concat(Enumerable.Range(0, 50).Select(i => (4_000L - i, $"older {i}")))
            .ToList();
        var server = new StubServer("/api/v1/logdata/log", "Timestamp", entries);

        var (messages, warnings) = await ReadAsync(server, ExportLog.LogKind.Stored, null);

        Assert.AreEqual(500, messages.Count(x => x.StartsWith("same second")));
        Assert.AreEqual(500, messages.Where(x => x.StartsWith("same second")).Distinct().Count());
        CollectionAssert.AreEqual(Enumerable.Range(0, 50).Select(i => $"older {i}").ToList(), messages.Skip(500).ToList());
        Assert.AreEqual(1, warnings.Count);
        StringAssert.Contains("500", warnings[0]);
    }
}
