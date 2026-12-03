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
using System.CommandLine;
using System.Linq;
using Duplicati.CommandLine.ConfigureTool.Commands;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the configure tool reads a settings encryption key that names a secret from the
/// secret provider, as the server does
/// </summary>
[NonParallelizable]
public class ConfigureToolSecretProviderTests
{
    private const string SecretName = "DUPLICATI_CONFIGURE_TOOL_TEST_KEY";
    private const string SecretValue = "the-real-settings-key";

    [SetUp]
    public void SetUp()
        => Environment.SetEnvironmentVariable(SecretName, SecretValue);

    [TearDown]
    public void TearDown()
        => Environment.SetEnvironmentVariable(SecretName, null);

    [Test]
    public void ANamedKeyIsReadFromTheSecretProvider()
        => Assert.That(HttpsCommand.ResolveSettingsEncryptionKey("$" + SecretName, "env://", null), Is.EqualTo(SecretValue));

    [Test]
    public void TheSecretPatternIsUsed()
        => Assert.That(HttpsCommand.ResolveSettingsEncryptionKey("%" + SecretName, "env://", "%"), Is.EqualTo(SecretValue));

    [Test]
    public void AKeyIsUsedAsItIsWithoutASecretProvider()
        => Assert.That(HttpsCommand.ResolveSettingsEncryptionKey("$" + SecretName, null, null), Is.EqualTo("$" + SecretName));

    [Test]
    public void AKeyThatIsNotASecretNameIsUsedAsItIs()
        => Assert.That(HttpsCommand.ResolveSettingsEncryptionKey("plain-key", "env://", null), Is.EqualTo("plain-key"));

    [Test]
    public void NoKeyStaysNoKey()
        => Assert.That(HttpsCommand.ResolveSettingsEncryptionKey(null, "env://", null), Is.Null);

    /// <summary>
    /// Every command that opens the database takes the secret provider options, so the
    /// command line the server is started with can be used for the tool
    /// </summary>
    [Test]
    public void EveryDatabaseCommandTakesTheSecretProviderOptions()
    {
        var commands = new[]
        {
            HttpsCommand.CreateGenerateCommand(),
            HttpsCommand.CreateRenewCommand(),
            HttpsCommand.CreateRegenerateCaCommand(),
            HttpsCommand.CreateRemoveCommand(),
            HttpsCommand.CreateShowCommand(),
            HttpsCommand.CreateExportCommand(),
            HttpsCommand.CreateExportCaCommand(),
        };

        foreach (var command in commands)
        {
            var result = command.Parse(["--settings-encryption-key", "$" + SecretName, "--secret-provider", "env://", "--secret-provider-pattern", "$"]);
            Assert.That(result.Errors.Select(x => x.Message), Is.Empty, $"The {command.Name} command does not take the secret provider options");
        }
    }
}
