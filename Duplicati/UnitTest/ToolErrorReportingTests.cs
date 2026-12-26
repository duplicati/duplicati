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
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The tools report an error from a command as a message and an exit code, instead of crashing
/// </summary>
[TestFixture]
[NonParallelizable] // Redirects Console.Out
public class ToolErrorReportingTests
{
    /// <summary>
    /// Runs a tool and captures what it writes
    /// </summary>
    /// <param name="main">The tool to run</param>
    /// <returns>The exit code and the output</returns>
    private static async Task<(int ExitCode, string Output)> RunAsync(Func<Task<int>> main)
    {
        var originalOut = Console.Out;
        var output = new StringWriter();
        try
        {
            Console.SetOut(output);
            return (await main(), output.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
        }
    }

    [Test]
    [Category("DatabaseTool")]
    public async Task DatabaseToolReportsAnUnsupportedVersionAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        var database = Path.Combine(folder, "local.sqlite");
        await File.WriteAllBytesAsync(database, []);

        var (exitCode, output) = await RunAsync(() => CommandLine.DatabaseTool.Program.MainAsync(["upgrade", database, "--local-version", "9999"]));

        Assert.That(exitCode, Is.EqualTo(2));
        Assert.That(output, Does.Contain("9999").And.Not.Contain("   at "));
    }

    [Test]
    [Category("DatabaseTool")]
    public async Task DatabaseToolReportsAFailedCommandAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        var database = Path.Combine(folder, "local.sqlite");
        await File.WriteAllBytesAsync(database, []);

        var (exitCode, output) = await RunAsync(() => CommandLine.DatabaseTool.Program.MainAsync(["execute", database, "SELECT * FROM NoSuchTable"]));

        Assert.That(exitCode, Is.EqualTo(1));
        Assert.That(output, Does.Contain("NoSuchTable"));
    }

    [Test]
    [Category("DatabaseTool")]
    public async Task ExecuteDoesNotCreateAMissingDatabaseAsync()
    {
        using var folder = new Library.Utility.TempFolder();
        var database = Path.Combine(folder, "missing.sqlite");

        var (exitCode, output) = await RunAsync(() => CommandLine.DatabaseTool.Program.MainAsync(["execute", database, "SELECT 1"]));

        Assert.That(File.Exists(database), Is.False);
        Assert.That(exitCode, Is.EqualTo(2));
        Assert.That(output, Does.Contain("does not exist"));
    }

    [Test]
    [Category("ConfigureTool")]
    public async Task ConfigureToolReportsAMissingDatabaseAsync()
    {
        using var folder = new Library.Utility.TempFolder();

        var (exitCode, output) = await RunAsync(() => CommandLine.ConfigureTool.Program.MainAsync(["https", "show", "--datafolder", folder]));

        Assert.That(exitCode, Is.EqualTo(2));
        Assert.That(output, Does.Contain("DatabaseNotFound").And.Not.Contain("   at "));
    }
}
