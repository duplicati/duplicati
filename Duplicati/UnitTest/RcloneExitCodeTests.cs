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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using NUnit.Framework;
using Rclone = Duplicati.Library.Backend.Rclone;

namespace Duplicati.UnitTest;

/// <summary>
/// With --log-file or --quiet in the options, rclone writes no errors to the error stream, and only
/// the exit code tells that it failed. The stand-in for rclone is a script that ends with a given code.
/// </summary>
public class RcloneExitCodeTests : BasicSetupHelper
{
    private Rclone CreateBackend(int exitCode)
    {
        var script = Path.Combine(BASEFOLDER, OperatingSystem.IsWindows() ? "exit-rclone.cmd" : "exit-rclone.sh");
        if (OperatingSystem.IsWindows())
            File.WriteAllText(script, $"@exit {exitCode}\r\n");
        else
        {
            File.WriteAllText(script, $"#!/bin/sh\nexit {exitCode}\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return new Rclone("rclone://remote/folder", new Dictionary<string, string?> { ["rclone-executable"] = script });
    }

    private Task PutAsync(int exitCode)
    {
        var file = Path.Combine(BASEFOLDER, "upload.bin");
        File.WriteAllText(file, "data");
        return CreateBackend(exitCode).PutAsync("a.zip", file, CancellationToken.None);
    }

    [Test]
    [Category("Targeted")]
    public void AFailedUploadWithoutOutputIsReported()
        => Assert.That(Assert.CatchAsync(() => PutAsync(1))?.Message, Does.Contain("exit code 1"));

    [TestCase(0)]
    [TestCase(9)]
    [Category("Targeted")]
    public async Task ASuccessfulUploadIsAccepted(int exitCode)
        => await PutAsync(exitCode);

    [TestCase(3)]
    [TestCase(4)]
    [Category("Targeted")]
    public void AMissingFileOrFolderIsReportedAsMissing(int exitCode)
    {
        var backend = CreateBackend(exitCode);
        Assert.CatchAsync<FileMissingException>(() => backend.GetAsync("a.zip", Path.Combine(BASEFOLDER, "download.bin"), CancellationToken.None));
        Assert.CatchAsync<FolderMissingException>(async () => await backend.ListAsync(CancellationToken.None).ToListAsync());
    }
}
