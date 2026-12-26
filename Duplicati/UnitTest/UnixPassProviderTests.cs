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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// gpg, which pass uses, also writes to the error stream when it succeeds, so only the exit code tells
/// that pass failed. The stand-in for pass is a script.
/// </summary>
#pragma warning disable CA1416 // The script also runs on Windows
public class UnixPassProviderTests : BasicSetupHelper
{
    private async Task<string> ResolveAsync(int exitCode)
    {
        var windows = OperatingSystem.IsWindows();
        var script = Path.Combine(BASEFOLDER, windows ? "stand-in-pass.cmd" : "stand-in-pass.sh");
        File.WriteAllText(script, windows
            ? $"@echo a message 1>&2\r\n@echo the secret\r\n@exit {exitCode}\r\n"
            : $"#!/bin/sh\necho a message >&2\necho the secret\nexit {exitCode}\n");
        if (!windows)
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var provider = new UnixPassProvider();
        await provider.InitializeAsync(new Uri("pass://?pass-command=" + Uri.EscapeDataString(script)), CancellationToken.None);
        return (await provider.ResolveSecretsAsync(["key"], CancellationToken.None))["key"];
    }

    [Test]
    [Category("Targeted")]
    public async Task AMessageOnTheErrorStreamIsNotAFailureAsync()
        => Assert.That(await ResolveAsync(0), Is.EqualTo("the secret"));

    [Test]
    [Category("Targeted")]
    public void AnExitCodeIsReportedWithTheMessage()
    {
        var ex = Assert.ThrowsAsync<UserInformationException>(() => ResolveAsync(2));
        Assert.That(ex!.Message, Does.Contain("exit code 2").And.Contain("a message"));
    }
}
#pragma warning restore CA1416
