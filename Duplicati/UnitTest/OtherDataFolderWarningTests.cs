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
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.RestAPI;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization;
using Duplicati.WebserverCore.Abstractions;
using NUnit.Framework;
using Program = Duplicati.Server.Program;

namespace Duplicati.UnitTest;

/// <summary>
/// Running Duplicati as the Windows service instead of as a user, or the other way round, uses another
/// data folder, so the backups seem to be gone. A server without backups warns when another data folder
/// has a server database (#7664).
/// </summary>
[TestFixture]
public class OtherDataFolderWarningTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "datafolders");
    private static readonly string Own = Path.Combine(Root, "user", "Duplicati");
    private static readonly string Service = Path.Combine(Root, "service", "Duplicati");
    private static readonly string OtherUser = Path.Combine(Root, "other", "Duplicati");

    [Test]
    public void AnotherFolderWithAServerDatabaseIsFound()
        => Assert.That(Program.FindOtherDataFolders(Own, [(Service, true)], _ => true), Is.EqualTo(new[] { Service }));

    [Test]
    public void AFolderWithoutAServerDatabaseIsNotFound()
        => Assert.That(Program.FindOtherDataFolders(Own, [(Service, true)], _ => false), Is.Empty);

    [Test]
    public void TheFolderInUseIsNotFound()
    {
        // The data folder is passed with a trailing separator, and its case can differ on Windows
        var own = OperatingSystem.IsWindows() ? Own.ToUpperInvariant() : Own;
        Assert.That(Program.FindOtherDataFolders(own + Path.DirectorySeparatorChar, [(Own, true), (Service, true)], _ => true), Is.EqualTo(new[] { Service }));
    }

    [Test]
    public void AnUnreadableFolderIsFoundOnlyWhereItCounts()
    {
        // The folder of the service is locked down, so a user only sees that it exists; the profile
        // of another user cannot be read either, and is not reported
        var found = Program.FindOtherDataFolders(Own, [(Service, true), (OtherUser, false)], _ => null);
        Assert.That(found, Is.EqualTo(new[] { Service }));
    }

    [Test]
    public void AFolderIsFoundOnce()
        => Assert.That(Program.FindOtherDataFolders(Own, [(Service, true), (Service, false)], _ => true), Is.EqualTo(new[] { Service }));

    [Test]
    public void TheServerDatabaseIsLookedForInTheFolder()
    {
        var folder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        try
        {
            Assert.That(Program.HasServerDatabase(folder), Is.False, "A missing folder has no database");

            Directory.CreateDirectory(folder);
            Assert.That(Program.HasServerDatabase(folder), Is.False, "An empty folder has no database");

            File.WriteAllText(Path.Combine(folder, DataFolderManager.SERVER_DATABASE_FILENAME), "");
            Assert.That(Program.HasServerDatabase(folder), Is.True);
        }
        finally
        {
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    private sealed class TestApplicationSettings(string dataFolder) : IApplicationSettings
    {
        public Action? StartOrStopUsageReporter { get; set; }
        public string DataFolder => dataFolder;
        public string Origin { get; set; } = "UnitTest";
        public CancellationToken ApplicationExit => CancellationToken.None;
        public void SignalApplicationExit() { }
        public Library.Interface.ISecretProvider? SecretProvider { get; set; }
        public Library.Interface.ISecretProvider? DefaultSecretProvider { get; set; }
        public bool SettingsEncryptionKeyProvidedExternally { get; set; }
    }

    private string dataFolder = string.Empty;
    private Connection connection = null!;

    [SetUp]
    public void Setup()
    {
        dataFolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
        Directory.CreateDirectory(dataFolder);
        var options = new Dictionary<string, string?> { { "disable-default-secret-provider", "true" } };
        connection = Program.GetDatabaseConnection(new TestApplicationSettings(dataFolder), options, true, false);
    }

    [TearDown]
    public void TearDown()
    {
        connection?.Dispose();
        try { Directory.Delete(dataFolder, true); } catch { }
    }

    private Server.Serialization.Interface.INotification[] Warnings()
        => connection.GetNotifications().Where(x => x.Action == Program.NOTIFICATION_OTHER_DATA_FOLDER).ToArray();

    [Test]
    [Category("Notifications")]
    public void TheWarningNamesTheFolderAndTheGuide()
    {
        Program.EmitOtherDataFolderWarning(connection, false, () => [Service], true);

        var warning = Warnings().Single();
        Assert.That(warning.Type, Is.EqualTo(NotificationType.Warning));
        Assert.That(warning.Message, Does.Contain(Service));
        Assert.That(warning.Message, Does.Contain("https://docs.duplicati.com/platform-specific-guides/using-duplicati-with-windows/migrating-between-user-and-windows-service"));
    }

    [Test]
    [Category("Notifications")]
    public void TheWarningIsShownOnce()
    {
        Program.EmitOtherDataFolderWarning(connection, false, () => [Service], true);
        Program.EmitOtherDataFolderWarning(connection, false, () => [Service], true);

        Assert.That(Warnings(), Has.Length.EqualTo(1));
    }

    [Test]
    [Category("Notifications")]
    public void NoOtherFolderGivesNoWarning()
    {
        Program.EmitOtherDataFolderWarning(connection, false, () => [], true);

        Assert.That(Warnings(), Is.Empty);
    }

    [Test]
    [Category("Notifications")]
    public void AServerWithBackupsIsNotWarnedAndTheWarningIsRemoved()
    {
        Program.EmitOtherDataFolderWarning(connection, false, () => [Service], true);
        Assert.That(Warnings(), Has.Length.EqualTo(1));

        // The folders are not looked at when the server has backups
        Program.EmitOtherDataFolderWarning(connection, true, () => throw new AssertionException("The folders were looked at"), true);

        Assert.That(Warnings(), Is.Empty);
    }

    [Test]
    [Category("Notifications")]
    public void TheWarningIsNotShownBetweenVersions()
    {
        // Like the other configuration warnings, it is not shown again on every start
        Program.EmitOtherDataFolderWarning(connection, false, () => throw new AssertionException("The folders were looked at"), false);

        Assert.That(Warnings(), Is.Empty);
    }

    [Test]
    [Category("Notifications")]
    public void ANewServerDatabaseIsCheckedOnItsFirstStart()
    {
        // The configuration warnings are shown when the version differs from the one last checked, and
        // a new server database, as made after switching to the service, has not been checked yet
        Assert.That(connection.ApplicationSettings.LastConfigIssueCheckVersion, Is.Not.EqualTo(UpdaterManager.SelfVersion.Version));
    }

    [Test]
    [Category("Notifications")]
    public void AFailedLookIsNotAWarning()
    {
        Program.EmitOtherDataFolderWarning(connection, false, () => throw new UnauthorizedAccessException(), true);

        Assert.That(Warnings(), Is.Empty);
    }
}
