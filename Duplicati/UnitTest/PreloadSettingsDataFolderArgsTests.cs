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
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Common.IO;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The options that choose the data folder, and whether an insecure one is accepted, are read
/// from the process command line and environment, so arguments in preload.json did not set them
/// (issue #8106). They are now also applied as environment variables.
/// </summary>
[NonParallelizable]
public class PreloadSettingsDataFolderArgsTests
{
    private static readonly string PortableVariable = DataFolderManager.GetOptionVariableName(DataFolderManager.PORTABLE_MODE_OPTION);
    private static readonly string DataFolderVariable = DataFolderManager.GetOptionVariableName(DataFolderManager.SERVER_DATAFOLDER_OPTION);

    private readonly Dictionary<string, string?> _saved = new();
    private string _folder = null!;

    [SetUp]
    public void SetUp()
    {
        foreach (var name in new[] { PortableVariable, DataFolderVariable, Util.AllowInsecureDatafolderEnvVar })
        {
            _saved[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }
        _folder = Path.Combine(Path.GetTempPath(), $"duplicati-preload-datafolder-{Guid.NewGuid():N}");
    }

    [TearDown]
    public void TearDown()
    {
        foreach (var kv in _saved)
            Environment.SetEnvironmentVariable(kv.Key, kv.Value);
        _saved.Clear();
    }

    [Test]
    public void TheDataFolderInThePreloadArgumentsIsUsed()
    {
        var arguments = Array.Empty<string>();
        PreloadSettingsLoader.ApplyPreloadArguments(ref arguments, [$"--server-datafolder={_folder}", "--some-other-option=1"]);

        Assert.That(arguments, Is.EqualTo(new[] { $"--server-datafolder={_folder}", "--some-other-option=1" }));
        Assert.That(DataFolderManager.GetDataFolder(DataFolderManager.AccessMode.ProbeOnly), Is.EqualTo(Util.AppendDirSeparator(_folder)));
    }

    [Test]
    public void TheCommandLineWinsOverThePreloadArguments()
    {
        string[] arguments = ["--server-datafolder=/from/the/command/line"];
        PreloadSettingsLoader.ApplyPreloadArguments(ref arguments, [$"--server-datafolder={_folder}"]);

        Assert.That(arguments, Is.EqualTo(new[] { "--server-datafolder=/from/the/command/line" }));
        Assert.That(Environment.GetEnvironmentVariable(DataFolderVariable), Is.Null);
    }

    [Test]
    public void AVariableThatIsSetIsNotOverwritten()
    {
        Environment.SetEnvironmentVariable(PortableVariable, "false");
        var arguments = Array.Empty<string>();
        PreloadSettingsLoader.ApplyPreloadArguments(ref arguments, ["--portable-mode"]);

        Assert.That(Environment.GetEnvironmentVariable(PortableVariable), Is.EqualTo("false"));
    }

    [TestCase(new[] { "--portable-mode" }, "true")]
    [TestCase(new[] { "--portable-mode=false" }, "false")]
    [TestCase(new[] { "--portable-mode", "false" }, "false")]
    [TestCase(new[] { "--portable-mode", "--other" }, "true")]
    [TestCase(new[] { "--portable-mode=false", "--PORTABLE-MODE=true" }, "true")]
    public void APortableModeArgumentIsReadAsOnTheCommandLine(string[] args, string expected)
    {
        var variables = PreloadSettingsLoader.GetEarlyOptionVariables(args);
        Assert.That(variables, Is.EqualTo(new Dictionary<string, string?> { [PortableVariable] = expected }));
    }

    [Test]
    public void TheThreeOptionsAreFoundAndOthersAreNot()
    {
        var variables = PreloadSettingsLoader.GetEarlyOptionVariables(
            ["--portable-mode", "--allow-insecure-datafolder", "--server-datafolder=\"C:\\data\"", "--settings-encryption-key=secret", "--read-config-from-db"]);

        Assert.That(variables, Is.EqualTo(new Dictionary<string, string?>
        {
            [PortableVariable] = "true",
            [Util.AllowInsecureDatafolderEnvVar] = "true",
            [DataFolderVariable] = "C:\\data",
        }));
    }
}
