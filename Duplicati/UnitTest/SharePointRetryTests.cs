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
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Duplicati.Library.Backend;
using Microsoft.SharePoint.Client;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// When the connection fails before a transfer, the transfer is tried again with a new context, and
/// must not run a second time after that. A download was written twice to the same file, and an
/// upload with --binary-direct-mode was replaced by an empty file, as its stream was already read.
/// No network: the requests of the contexts are answered by the test.
/// </summary>
public class SharePointRetryTests : BasicSetupHelper
{
    /// <summary>
    /// Answers the query for the file or folder, serves the file, and keeps the content of each upload
    /// </summary>
    private sealed class FakeServer : WebRequestExecutorFactory
    {
        public static readonly byte[] Content = Encoding.UTF8.GetBytes("the content of the volume");

        public readonly List<byte[]> Uploads = [];

        /// <summary>When set, the connection of the next query fails</summary>
        public bool FailNextQuery;

        public override WebRequestExecutor CreateWebRequestExecutor(ClientRuntimeContext context, string requestUrl)
            => new Executor(this, requestUrl);

        private sealed class Executor(FakeServer server, string url) : WebRequestExecutor
        {
            private readonly MemoryStream m_request = new();
            private readonly WebHeaderCollection m_requestHeaders = [];
            private byte[] m_response = [];

            public override string RequestContentType { get; set; } = "";
            public override string RequestMethod { get; set; } = "POST";
            public override bool RequestKeepAlive { get; set; }
            public override WebHeaderCollection RequestHeaders => m_requestHeaders;
            public override HttpStatusCode StatusCode => HttpStatusCode.OK;
            public override string ResponseContentType => "application/json";
            public override WebHeaderCollection ResponseHeaders { get; } = [];

            public override Stream GetRequestStream() => m_request;
            public override Stream GetResponseStream() => new MemoryStream(m_response);
            public override Task ExecuteAsync()
            {
                Execute();
                return Task.CompletedTask;
            }

            public override void Execute()
            {
                if (!url.Contains("ProcessQuery", StringComparison.OrdinalIgnoreCase))
                {
                    if (RequestMethod == "GET")
                        m_response = Content;
                    else
                        server.Uploads.Add(m_request.ToArray());
                    return;
                }

                if (server.FailNextQuery)
                {
                    server.FailNextQuery = false;
                    throw new WebException("The connection was closed", WebExceptionStatus.ConnectionClosed);
                }

                var parts = new List<string> { """{"SchemaVersion":"15.0.0.0","LibraryVersion":"16.0.0.0","ErrorInfo":null}""" };
                var request = XDocument.Parse(Encoding.UTF8.GetString(m_request.ToArray()).TrimStart('\uFEFF'));
                var type = request.ToString().Contains("GetFileByServerRelativeUrl", StringComparison.Ordinal) ? "SP.File" : "SP.Folder";
                foreach (var action in request.Descendants().First(x => x.Name.LocalName == "Actions").Elements())
                {
                    parts.Add(action.Attribute("Id")!.Value);
                    parts.Add(action.Name.LocalName == "Query"
                        ? $$"""{"_ObjectType_":"{{type}}","Exists":true,"ServerRelativeUrl":"/sites/site/folder"}"""
                        : """{"IsNull":false}""");
                }
                m_response = Encoding.UTF8.GetBytes($"[{string.Join(",", parts)}]");
            }
        }
    }

    private static SharePointBackend CreateBackend(FakeServer server)
        => new("mssp://example.invalid/sites/site/folder", new Dictionary<string, string?>
        {
            ["auth-username"] = "user@example.invalid",
            ["auth-password"] = "password",
            ["binary-direct-mode"] = "true",
        })
        {
            ContextFactory = () => new ClientContext("https://example.invalid/sites/site") { WebRequestExecutorFactory = server, FormDigestHandlingEnabled = false },
        };

    [Test]
    [Category("Backend")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheFileIsReceivedOnceAsync(bool firstQueryFails)
    {
        using var backend = CreateBackend(new FakeServer { FailNextQuery = firstQueryFails });
        using var target = new MemoryStream();
        await backend.GetAsync("file", target, CancellationToken.None);

        Assert.That(target.ToArray(), Is.EqualTo(FakeServer.Content));
    }

    [Test]
    [Category("Backend")]
    [TestCase(false)]
    [TestCase(true)]
    public async Task TheFileIsSentOnceAsync(bool firstQueryFails)
    {
        var server = new FakeServer { FailNextQuery = firstQueryFails };
        using var backend = CreateBackend(server);
        await backend.PutAsync("file", new MemoryStream(FakeServer.Content), CancellationToken.None);

        Assert.That(server.Uploads, Has.Count.EqualTo(1));
        Assert.That(server.Uploads[0], Is.EqualTo(FakeServer.Content));
    }
}
