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
using System.Runtime.Versioning;
using System.Threading;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The arguments of a program can be read by other users of the machine,
/// so a url with a signin token must not be passed to the browser as an argument.
/// </summary>
[NonParallelizable]
public class OpenUrlWithSecretTests
{
    [Test]
    [Category("Authentication")]
    [Platform("Linux,MacOsX")]
    [UnsupportedOSPlatform("windows")]
    public void SecretIsNotPassedAsArgument()
    {
        const string secret = "secret-value-1234";
        var url = "http://localhost:8200/signin.html#token=" + secret;

        using var folder = new Library.Utility.TempFolder();
        var argsFile = Path.Combine(folder, "args.txt");
        var browser = Path.Combine(folder, "browser.sh");

        // Stands in for the browser, and writes down what it was asked to open
        File.WriteAllText(browser, "#!/bin/sh\nprintf '%s' \"$*\" > \"" + argsFile + ".tmp\"\nmv \"" + argsFile + ".tmp\" \"" + argsFile + "\"\n");
        File.SetUnixFileMode(browser, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        UrlUtility.OpenURLWithSecret(url, browser);

        for (var i = 0; i < 100 && !File.Exists(argsFile); i++)
            Thread.Sleep(100);

        Assert.That(File.Exists(argsFile), Is.True, "The browser was not started");
        var args = File.ReadAllText(argsFile);
        Assert.That(args, Does.Not.Contain(secret));
        Assert.That(args, Does.StartWith("file://"));

        var redirectFile = new Uri(args).LocalPath;
        try
        {
            Assert.That(File.GetUnixFileMode(redirectFile), Is.EqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite));
            Assert.That(File.ReadAllText(redirectFile), Does.Contain(secret));
        }
        finally
        {
            File.Delete(redirectFile);
        }
    }
}
