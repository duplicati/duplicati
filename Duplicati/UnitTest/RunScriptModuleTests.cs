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
using System.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Modules.Builtin;
using Duplicati.Library.Utility;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests what the script module reads from a script, and what it tells a script
/// </summary>
[TestFixture]
[Category("Border")]
public class RunScriptModuleTests
{
    /// <summary>
    /// Writes a script for the current operating system
    /// </summary>
    private static string WriteScript(string folder, string name, string windows, string unix)
    {
        var path = Path.Combine(folder, name + (OperatingSystem.IsWindows() ? ".bat" : ".sh"));
        File.WriteAllText(path, OperatingSystem.IsWindows() ? "@echo off\r\n" + windows + "\r\n" : "#!/bin/sh\n" + unix + "\n");
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// Runs the script before the operation, and returns the options it has set
    /// </summary>
    private static Dictionary<string, string?> RunBefore(string script)
    {
        var options = new Dictionary<string, string?> { ["run-script-before"] = script };
        var module = new RunScript();
        module.Configure(options);
        try
        {
            var url = "file://target";
            string[]? paths = ["source"];
            module.OnStart("Backup", ref url, ref paths);
        }
        finally
        {
            module.OnFinish(null, null);
        }

        return options;
    }

    /// <summary>
    /// The line ending that a script writes depends on its language, not on the operating system
    /// </summary>
    [Test]
    public void OptionsAreReadWithAnyLineEnding()
    {
        using var folder = new TempFolder();
        var output = Path.Combine(folder, "output.txt");
        File.WriteAllText(output, "--first=1\n--second=2\r\n--third=3\n");

        var options = RunBefore(WriteScript(folder, "before", $"type \"{output}\"", $"cat '{output}'"));
        Assert.That(options["first"], Is.EqualTo("1"));
        Assert.That(options.GetValueOrDefault("second"), Is.EqualTo("2"));
        Assert.That(options["third"], Is.EqualTo("3"));
    }

    /// <summary>
    /// A program that the script leaves running keeps the output open, but the script has written its output
    /// </summary>
    [Test]
    public void OutputIsReadWhenAnotherProgramKeepsRunning()
    {
        using var folder = new TempFolder();
        var options = RunBefore(WriteScript(folder, "before",
            "echo --first=1\r\nstart /b ping -n 9 127.0.0.1 >nul",
            "echo --first=1\nsleep 8 &"));
        Assert.That(options.GetValueOrDefault("first"), Is.EqualTo("1"));
    }

    /// <summary>
    /// The script that runs after the operation also runs when the first script has stopped the operation
    /// </summary>
    [Test]
    public void ScriptAfterStoppedOperationKnowsTheOperation()
    {
        using var folder = new TempFolder();
        var output = Path.Combine(folder, "output.txt");
        var module = new RunScript();
        module.Configure(new Dictionary<string, string?>
        {
            ["run-script-before"] = WriteScript(folder, "before", "exit /b 1", "exit 1"),
            ["run-script-after"] = WriteScript(folder, "after",
                $"echo [%DUPLICATI__OPERATIONNAME%][%DUPLICATI__REMOTEURL%][%DUPLICATI__LOCALPATH%]>\"{output}\"",
                $"echo \"[$DUPLICATI__OPERATIONNAME][$DUPLICATI__REMOTEURL][$DUPLICATI__LOCALPATH]\">'{output}'")
        });

        var url = "file://target";
        string[]? paths = ["source"];
        var stopped = Assert.Throws<OperationAbortException>(() => module.OnStart("Backup", ref url, ref paths));
        module.OnFinish(null, stopped);

        Assert.That(File.ReadAllText(output).Trim(), Is.EqualTo("[Backup][file://target][source]"));
    }
}
