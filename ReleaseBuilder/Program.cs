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

using System.CommandLine;

namespace ReleaseBuilder;

/// <summary>
/// Entry point for the executable
/// </summary>
class Program
{
    /// <summary>
    /// The build packages that are produced when no targets are requested
    /// </summary>
    public static readonly IReadOnlyList<PackageTarget> DefaultPackageTargets = new[] {
        "win-x64-gui.zip",
        "win-x64-gui.msi",
        "win-arm64-gui.zip",
        "win-arm64-gui.msi",
        "win-x64-agent.msi",
        "win-arm64-agent.msi",
        "win-x64-agent.zip",
        "win-arm64-agent.zip",

        "linux-x64-gui.zip",
        "linux-x64-gui.deb",
        "linux-x64-gui.rpm",
        "linux-x64-gui.appimage",
        "linux-x64-cli.zip",
        "linux-x64-cli.deb",
        "linux-x64-cli.rpm",
        "linux-x64-cli.docker",
        "linux-x64-cli.spk",
        "linux-x64-cli.qpkg",
        "linux-x64-agent.zip",
        "linux-x64-agent.deb",
        "linux-x64-agent.rpm",
        "linux-x64-agent.docker",

        "linux-arm7-gui.zip",
        "linux-arm7-gui.deb",
        "linux-arm7-gui.appimage",
        "linux-arm7-cli.zip",
        "linux-arm7-cli.deb",
        "linux-arm7-cli.docker",
        "linux-arm7-cli.spk",
        "linux-arm7-cli.qpkg",
        "linux-arm7-agent.zip",
        "linux-arm7-agent.deb",

        "linux-arm64-gui.zip",
        "linux-arm64-gui.deb",
        "linux-arm64-gui.rpm",
        "linux-arm64-gui.appimage",
        "linux-arm64-cli.zip",
        "linux-arm64-cli.deb",
        "linux-arm64-cli.rpm",
        "linux-arm64-cli.docker",
        "linux-arm64-cli.spk",
        "linux-arm64-cli.qpkg",
        "linux-arm64-agent.zip",
        "linux-arm64-agent.deb",
        "linux-arm64-agent.rpm",
        "linux-arm64-agent.docker",

        "macos-x64-gui.dmg",
        "macos-x64-gui.pkg",
        "macos-x64-agent.pkg",
        "macos-x64-cli.pkg",
        "macos-arm64-gui.dmg",
        "macos-arm64-gui.pkg",
        "macos-arm64-agent.pkg",
        "macos-arm64-cli.pkg",
    }
    .Select(x => PackageTarget.ParsePackageId(x))
    .Distinct()
    .ToList();

    /// <summary>
    /// The build packages that can be requested explicitly but are not built by default
    /// </summary>
    public static readonly IReadOnlyList<PackageTarget> OptionalPackageTargets = new[] {
        "win-x86-gui.zip",
        "win-x86-gui.msi",
    }
    .Select(x => PackageTarget.ParsePackageId(x))
    .Distinct()
    .ToList();

    /// <summary>
    /// All supported build packages, both default and optional
    /// </summary>
    public static readonly IReadOnlyList<PackageTarget> SupportedPackageTargets = DefaultPackageTargets
        .Concat(OptionalPackageTargets)
        .Distinct()
        .ToList();

    /// <summary>
    /// The return code of the application; shared state
    /// </summary>
    public static int? ReturnCode = 0;

    /// <summary>
    /// Invokes the builder
    /// </summary>
    /// <param name="args"></param>
    /// <returns></returns>
    static async Task<int> Main(string[] args)
    {
        try
        {
            var rootCommand = new RootCommand("Build tool for Duplicati")
            {
                Build.Command.Create(),
                CreateKey.Command.Create(),
            };

            ReturnCode = await rootCommand.Parse(args).InvokeAsync();
        }
        catch (Exception ex)
        {
            Console.WriteLine(ex.ToString());
            ReturnCode = 1;
        }

        return ReturnCode ?? 2;
    }
}
