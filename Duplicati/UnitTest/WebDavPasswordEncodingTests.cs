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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The user name and password were sent as ASCII, so each other character became a question mark
/// </summary>
[TestFixture]
[Category("Backend")]
public class WebDavPasswordEncodingTests
{
    [TestCase("bob", "Pässwörd")]
    [TestCase("jürgen", "密码")]
    [TestCase("bob", "plain")]
    public async Task TheCredentialsAreSentAsUtf8(string username, string password)
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();

        using var server = new HttpListener();
        server.Prefixes.Add($"http://localhost:{port}/");
        server.Start();
        var received = Task.Run(async () =>
        {
            var context = await server.GetContextAsync();
            var authorization = context.Request.Headers["Authorization"];
            context.Response.StatusCode = (int)HttpStatusCode.Created;
            context.Response.Close();
            return authorization;
        });

        using var backend = new WEBDAV($"webdav://localhost:{port}/backup/", new Dictionary<string, string?>
        {
            ["auth-username"] = username,
            ["auth-password"] = password
        });
        await backend.CreateFolderAsync(CancellationToken.None);

        var header = await received;
        Assert.That(header, Does.StartWith("Basic "));
        Assert.That(Encoding.UTF8.GetString(Convert.FromBase64String(header!["Basic ".Length..])), Is.EqualTo($"{username}:{password}"));
    }
}
