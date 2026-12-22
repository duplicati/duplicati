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
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using Duplicati.Library.Localization;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The strings of the command line client and of the backup engine name the application
/// through <see cref="LocalizationService.AppName"/>, so a build with another name shows that name
/// </summary>
[NonParallelizable]
public class AppNameInStringsTests
{
    private const string Name = "Acme Backup";
    private string m_previousName = null!;

    [SetUp]
    public void SetUp()
    {
        m_previousName = LocalizationService.AppName;
        LocalizationService.AppName = Name;
    }

    [TearDown]
    public void TearDown()
        => LocalizationService.AppName = m_previousName;

    /// <summary>
    /// Reads every string of the Strings classes in the assembly, calling the ones that take arguments with "x"
    /// </summary>
    private static List<(string Member, string Value)> ReadStrings(Assembly assembly, string ns)
        => ReadStrings(assembly, t => t.Namespace == ns);

    /// <summary>
    /// Reads every string of the classes the filter picks, calling the ones that take arguments with "x"
    /// </summary>
    private static List<(string Member, string Value)> ReadStrings(Assembly assembly, Func<Type, bool> filter)
    {
        var result = new List<(string, string)>();
        foreach (var type in assembly.GetTypes().Where(filter))
        {
            foreach (var m in type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (m.ReturnType != typeof(string) || m.IsGenericMethod)
                    continue;
                var ps = m.GetParameters();
                if (ps.Any(p => p.ParameterType != typeof(string) && p.ParameterType != typeof(object)))
                    continue;

                var value = (string?)m.Invoke(null, ps.Select(_ => (object)"x").ToArray());
                if (value != null)
                    result.Add(($"{type.Name}.{m.Name}", value));
            }
        }
        return result;
    }

    [TestCase(typeof(Library.Main.Controller), "Duplicati.Library.Main.Strings")]
    [TestCase(typeof(CommandLine.Help), "Duplicati.CommandLine.Strings")]
    public void TheStringsShowTheNameOfTheBuild(Type inAssembly, string ns)
    {
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var strings = ReadStrings(inAssembly.Assembly, ns);
        Assert.That(strings, Is.Not.Empty);

        foreach (var (member, value) in strings)
            Assert.That(value, Does.Not.Contain(LocalizationService.AppNamePlaceholder), member);

        Assert.That(strings.Count(x => x.Value.Contains(Name)), Is.GreaterThan(0), "no string names the application");
    }

    /// <summary>
    /// The backends keep their strings in a Strings namespace, or in a class named Strings
    /// </summary>
    private static bool IsStringsType(Type t)
        => (t.Namespace?.EndsWith(".Strings", StringComparison.Ordinal) ?? false)
            || t.Name == "Strings"
            || t.DeclaringType?.Name == "Strings";

    [TestCase("Duplicati.Library.Backend.AzureBlob", "AzureBlobBackend.get_ArchiveClassesDescriptionLong")]
    [TestCase("Duplicati.Library.Backend.FTP", "Strings.get_DescriptionUseSSLShort")]
    [TestCase("Duplicati.Library.Backend.GoogleServices", "GoogleCloudStorage.get_ArchiveClassesDescriptionLong")]
    [TestCase("Duplicati.Library.Backend.Internxt", "InternxtBackend.PlanWithoutApiAccess")]
    [TestCase("Duplicati.Library.Backend.Rclone", "Rclone.get_RcloneLocalRepoLong")]
    [TestCase("Duplicati.Library.Backend.S3",
        "S3Backend.get_DescriptionUseSSLShort",
        "S3Backend.get_S3ArchiveClassesDescriptionLong",
        "S3Backend.S3ServerSideEncryptionDescriptionLong")]
    [TestCase("Duplicati.Library.Backend.Storj", "Storj.get_StorjSecretDescriptionLong")]
    [TestCase("Duplicati.Library.Backend.TahoeLAFS", "TahoeBackend.get_DescriptionUseSSLShort")]
    [TestCase("Duplicati.Library.Backend.Duplicati", "DuplicatiBackend.ErrorUnsupportedBackend")]
    [TestCase("Duplicati.Library.Encryption", "GPGEncryption.get_GpgprogrampathLong")]
    [TestCase("Duplicati.Library.Parity", "Par2Parity.get_Par2programpathLong")]
    [TestCase("Duplicati.Library.Modules.Builtin",
        "SendMail.get_TestMessageSubject",
        "SendMail.get_TestMessageBody",
        "SendTelegramMessage.get_TestMessage")]
    [TestCase("Duplicati.Library.RestAPI",
        "Program.SeriousError",
        "Program.ServerdatafolderLong",
        "Program.get_SkipMissedScheduledBackupsLong")]
    [TestCase("Duplicati.Library.Utility",
        "SslOptionsHelper.get_DescriptionUseSSLShort",
        "AuthIdSettingsHelper.get_OauthurlLong")]
    public void TheLibraryStringsShowTheNameOfTheBuild(string assemblyName, params string[] expectedMembers)
    {
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var strings = ReadStrings(Assembly.Load(assemblyName), IsStringsType);
        Assert.That(strings, Is.Not.Empty);

        foreach (var (member, value) in strings)
            Assert.That(value, Does.Not.Contain(LocalizationService.AppNamePlaceholder), member);

        // Adding a message should neither break this test nor hide a missing name in an existing one.
        var members = strings.Where(x => x.Value.Contains(Name)).Select(x => x.Member);
        Assert.That(members, Is.SupersetOf(expectedMembers), "strings that name the application");
    }

    [Test]
    public void NamesOfOtherThingsStay()
    {
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        // The help of the mirror tool is in a class of its own inside the backup engine
        var main = ReadStrings(typeof(Library.Main.Controller).Assembly, IsStringsType);
        Assert.That(main.Single(x => x.Member == "Strings.get_RootCommandDescription").Value, Does.Contain($"one {Name} destination a mirror"));

        // The default event log name and the OAuth server software keep their names
        var server = ReadStrings(Assembly.Load("Duplicati.Library.RestAPI"), IsStringsType);
        Assert.That(server.Single(x => x.Member.EndsWith(".get_LogwindowseventlogLong", StringComparison.Ordinal)).Value, Does.Contain("\"Duplicati 2\""));
        var utility = ReadStrings(Assembly.Load("Duplicati.Library.Utility"), IsStringsType);
        Assert.That(utility.Single(x => x.Member.EndsWith(".get_OauthurlLong", StringComparison.Ordinal)).Value, Does.StartWith($"{Name} uses an external server").And.Contain("your own Duplicati OAuth server"));
    }

    [Test]
    public void TheDuplicatiStorageKeepsItsName()
    {
        // "Duplicati Storage" is the name of a service, not of the application, so it stays
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var strings = ReadStrings(Assembly.Load("Duplicati.Library.Backend.Duplicati"), IsStringsType);
        Assert.That(strings.Single(x => x.Member == "DuplicatiBackend.get_DisplayName").Value, Is.EqualTo("Duplicati Storage Backend"));
        Assert.That(strings.Single(x => x.Member == "DuplicatiBackend.ErrorUnsupportedBackend").Value, Does.Contain($"this version of {Name} cannot use. Update {Name} to use"));
    }

    [Test]
    public void TheMainStringsNameTheApplicationThroughThePlaceholder()
    {
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var strings = ReadStrings(typeof(Library.Main.Controller).Assembly, "Duplicati.Library.Main.Strings");
        Assert.That(strings.Count(x => x.Value.Contains(Name)), Is.GreaterThanOrEqualTo(30));
        // An interpolated string writes the placeholder with doubled braces
        Assert.That(strings.Single(x => x.Member == "Options.get_DisableReplaceMissingMetadataLong").Value, Does.Contain($"command, {Name} will recover"));
    }

    /// <summary>
    /// Texts that name something other than the running application, so they keep "Duplicati"
    /// </summary>
    private static readonly string[] OtherNames =
    [
        // The Duplicati storage service, its backend and the module that lists its folders
        "Duplicati Storage",
        "Duplicati storage",
        "Duplicati Backup Folders",
        // The default Windows event log name, which the code that creates the event source also uses
        "\"Duplicati 2\"",
        // The OAuth server software
        "Duplicati OAuth server",
        // Versions of this product
        "Early versions of Duplicati",
        "Duplicati 2.0.8.1",
    ];

    [Test]
    public void NoStringWritesTheNameOfTheApplication()
    {
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var assemblies = Directory.GetFiles(AppContext.BaseDirectory, "Duplicati.*.dll")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(x => x != typeof(AppNameInStringsTests).Assembly.GetName().Name)
            .ToList();
        Assert.That(assemblies, Has.Count.GreaterThan(20));

        var found = new List<string>();
        foreach (var name in assemblies)
        {
            Assembly assembly;
            try { assembly = Assembly.Load(name!); }
            catch (BadImageFormatException) { continue; }

            foreach (var (member, value) in ReadStrings(assembly, IsStringsType))
            {
                var rest = OtherNames.Aggregate(value, (s, keep) => s.Replace(keep, string.Empty, StringComparison.Ordinal));
                if (rest.Contains("Duplicati", StringComparison.Ordinal))
                    found.Add($"{name}: {member}");
            }
        }

        Assert.That(found, Is.Empty, "strings that write \"Duplicati\" instead of {AppName}");
    }

    [Test]
    public void TheMessageForA7zVolumeShowsTheNameOfTheBuild()
    {
        // The message only names the application when the module is 7z, which the reading above does not pass
        using var _ = LocalizationService.TemporaryContext(new CultureInfo("en-US"));
        var method = typeof(Library.Main.Controller).Assembly.GetType("Duplicati.Library.Main.Strings.Common", true)!
            .GetMethod("CompressionModuleNotLoaded", BindingFlags.Static | BindingFlags.Public)!;
        var message = (string)method.Invoke(null, ["7z", "duplicati-b1.dblock.7z"])!;

        Assert.That(message, Does.Contain($"which {Name} no longer reads"));
    }

    [Test]
    public void TheHelpShowsTheNameOfTheBuild()
    {
        foreach (var topic in new[] { "changelog", "system-info", "logging", "filters", "errorlevel" })
        {
            using var writer = new StringWriter();
            CommandLine.Help.PrintUsage(writer, topic, new Dictionary<string, string?>());
            var output = writer.ToString();

            Assert.That(output, Does.Not.Contain("%APP_NAME%"), topic);
            Assert.That(output, Does.Contain(Name), topic);
        }
    }
}
