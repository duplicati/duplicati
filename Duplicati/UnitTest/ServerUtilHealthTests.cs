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
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;
using NUnit.Framework;
using ServerUtilProgram = Duplicati.CommandLine.ServerUtil.Program;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("ServerUtil")]
[NonParallelizable] // Redirects Console.Out and uses the shared OutputInterceptorBinder
public class ServerUtilHealthTests
{
    /// <summary>
    /// A server that accepts the connection and never answers is reported as unhealthy
    /// </summary>
    [Test]
    public async Task AServerThatDoesNotAnswerIsUnhealthyAsync()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var settingsFile = new Library.Utility.TempFile();
        File.WriteAllText(settingsFile, "[]");

        var originalOut = Console.Out;
        var output = new StringWriter();
        int exitCode;
        try
        {
            Console.SetOut(output);
            exitCode = await ServerUtilProgram.MainAsync(["health", "--json", "--hosturl", $"http://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/", "--settings-file", settingsFile]);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.That(exitCode, Is.EqualTo(1));
        using var result = JsonDocument.Parse(output.ToString());
        Assert.That(result.RootElement.GetProperty("Exceptions").GetArrayLength(), Is.EqualTo(0), output.ToString());
        Assert.That(result.RootElement.GetProperty("healthy").GetBoolean(), Is.False);
        Assert.That(result.RootElement.GetProperty("ExitCode").GetInt32(), Is.EqualTo(1));
    }
}
