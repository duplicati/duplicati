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
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The version option of the Google Cloud secret provider was read, but the latest version was always used
/// </summary>
[TestFixture]
public class GCSSecretVersionTests
{
    [TestCase("", "latest")]
    [TestCase("&version=latest", "latest")]
    [TestCase("&version=5", "5")]
    public async Task TheSecretIsReadInTheChosenVersionAsync(string option, string expected)
    {
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var requests = new ConcurrentQueue<string>();
        var server = ServeAsync(listener, requests);

        var provider = new GCSSecretProvider();
        await provider.InitializeAsync(new Uri($"gcsm://?project-id=project&api-type=rest&access-token=token&ext-endpoint=http://localhost:{port}{option}"), CancellationToken.None);
        var secrets = await provider.ResolveSecretsAsync(["key"], CancellationToken.None);

        listener.Stop();
        await server;
        Assert.That(secrets["key"], Is.EqualTo("value"));
        Assert.That(requests.Last(), Is.EqualTo($"/v1/projects/project/secrets/key/versions/{expected}:access"));
    }

    private static int FreePort()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private static async Task ServeAsync(HttpListener listener, ConcurrentQueue<string> requests)
    {
        try
        {
            while (true)
            {
                var context = await listener.GetContextAsync();
                var path = context.Request.Url!.AbsolutePath;
                requests.Enqueue(path);
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(path.EndsWith(":access")
                    ? $"{{\"payload\":{{\"data\":\"{Convert.ToBase64String("value"u8)}\"}}}}"
                    : "{}"));
                context.Response.Close();
            }
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
            // The listener was stopped
        }
    }
}
