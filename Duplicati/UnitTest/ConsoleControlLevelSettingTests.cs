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
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.Interface;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server.Database;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Tests the "console-control-level" server setting and how it is kept in step with the legacy
    /// "disable-console-control" switch, so an installation that disabled console control before
    /// the levels existed, or with a client that does not know them, keeps it disabled.
    /// </summary>
    [TestFixture]
    [Category("RemoteControl")]
    public class ConsoleControlLevelSettingTests
    {
        private const string LevelName = ServerSettings.CONST.CONSOLE_CONTROL_LEVEL;
        private const string LegacyName = ServerSettings.CONST.DISABLE_CONSOLE_CONTROL;

        private string _tempDataFolder = null!;
        private string _databasePath = null!;

        [SetUp]
        public void SetUp()
        {
            _tempDataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-console-level-test-{Guid.NewGuid()}");
            Directory.CreateDirectory(_tempDataFolder);
            _databasePath = Path.Combine(_tempDataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                if (Directory.Exists(_tempDataFolder))
                    Directory.Delete(_tempDataFolder, true);
            }
            catch
            {
            }
        }

        private async Task<Connection> MakeConnectionAsync()
        {
            var dbConnection = await SQLiteLoader.LoadConnectionAsync(_databasePath);
            DatabaseUpgrader.UpgradeDatabase(dbConnection, _databasePath, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
            return new Connection(dbConnection, true, null, _tempDataFolder, () => { });
        }

        /// <summary>
        /// Stores values the way another version would have, without going through the settings class.
        /// The settings are cached per connection, so this runs between connections.
        /// </summary>
        private async Task StoreRawSettingsAsync(params (string Name, string Value)[] values)
        {
            using (await MakeConnectionAsync()) { }

            await using var db = await SQLiteLoader.LoadConnectionAsync(_databasePath);
            foreach (var (name, value) in values)
            {
                await using var cmd = db.CreateCommand();
                cmd.CommandText = @$"INSERT OR REPLACE INTO ""Option"" (""BackupID"", ""Filter"", ""Name"", ""Value"") VALUES (-2, '', '{name}', '{value}')";
                Assert.AreEqual(1, await cmd.ExecuteNonQueryAsync(), "The setting should be stored");
            }
        }

        private static string? Stored(Connection connection, string name)
            => connection.GetSettings(Connection.SERVER_SETTINGS_ID).FirstOrDefault(x => x.Name == name)?.Value;

        private static void Update(Connection connection, params (string Name, string? Value)[] values)
            => connection.ApplicationSettings.UpdateSettings(values.ToDictionary(x => x.Name, x => x.Value), false);

        [Test]
        public async Task NewInstallationHasFullControl()
        {
            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(ConsoleControlLevel.Full, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task InstallationWithTheLegacySwitchKeepsControlDisabled()
        {
            await StoreRawSettingsAsync((LegacyName, "True"));

            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(ConsoleControlLevel.NoBackups, connection.ApplicationSettings.ConsoleControlLevel,
                "The legacy switch is the level that rejects proxied commands and backup management");
        }

        [Test]
        public async Task InstallationWithTheLegacySwitchOffHasFullControl()
        {
            await StoreRawSettingsAsync((LegacyName, "False"));

            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(ConsoleControlLevel.Full, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [TestCase(ConsoleControlLevel.Full, "False")]
        [TestCase(ConsoleControlLevel.NoProxy, "True")]
        [TestCase(ConsoleControlLevel.NoBackups, "True")]
        [TestCase(ConsoleControlLevel.ReportingOnly, "True")]
        public async Task SettingTheLevelStoresTheLegacySwitchAndSurvivesAReload(ConsoleControlLevel level, string legacy)
        {
            using (var connection = await MakeConnectionAsync())
            {
                Update(connection, (LevelName, level.ToString().ToLowerInvariant()));

                Assert.AreEqual(level, connection.ApplicationSettings.ConsoleControlLevel);
                Assert.AreEqual(level.ToString(), Stored(connection, LevelName), "The level is stored by its name");
                Assert.AreEqual(legacy, Stored(connection, LegacyName),
                    "A version that only knows the legacy switch must not allow more than the level");
            }

            using (var connection = await MakeConnectionAsync())
                Assert.AreEqual(level, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task ALegacyClientDisablingControlGetsTheLegacyLevel()
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, "Full"));

            Update(connection, (LegacyName, "True"));

            Assert.AreEqual(ConsoleControlLevel.NoBackups, connection.ApplicationSettings.ConsoleControlLevel);
            Assert.AreEqual("NoBackups", Stored(connection, LevelName));
        }

        [TestCase(ConsoleControlLevel.NoProxy)]
        [TestCase(ConsoleControlLevel.NoBackups)]
        [TestCase(ConsoleControlLevel.ReportingOnly)]
        public async Task ALegacyClientEnablingControlGetsFullControl(ConsoleControlLevel level)
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, level.ToString()));

            Update(connection, (LegacyName, "False"));

            Assert.AreEqual(ConsoleControlLevel.Full, connection.ApplicationSettings.ConsoleControlLevel);
            Assert.AreEqual("Full", Stored(connection, LevelName));
        }

        [TestCase(ConsoleControlLevel.NoProxy)]
        [TestCase(ConsoleControlLevel.ReportingOnly)]
        public async Task ALegacyClientKeepingControlDisabledKeepsTheLevel(ConsoleControlLevel level)
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, level.ToString()));

            Update(connection, (LegacyName, "True"));

            Assert.AreEqual(level, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task AClientSendingBackTheLevelItReadWithAChangedSwitchChangesTheLevel()
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, "ReportingOnly"));

            // A client that sends every setting back, and only knows the switch
            Update(connection, (LevelName, "ReportingOnly"), (LegacyName, "False"));
            Assert.AreEqual(ConsoleControlLevel.Full, connection.ApplicationSettings.ConsoleControlLevel);

            Update(connection, (LevelName, "Full"), (LegacyName, "True"));
            Assert.AreEqual(ConsoleControlLevel.NoBackups, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task ANewLevelWinsOverTheSwitchSentWithIt()
        {
            using var connection = await MakeConnectionAsync();

            Update(connection, (LevelName, "NoProxy"), (LegacyName, "False"));

            Assert.AreEqual(ConsoleControlLevel.NoProxy, connection.ApplicationSettings.ConsoleControlLevel);
            Assert.AreEqual("True", Stored(connection, LegacyName));
        }

        [TestCase(null)]
        [TestCase("")]
        public async Task AnEmptyLevelLeavesTheLevelAlone(string? empty)
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, "ReportingOnly"));

            Update(connection, (LevelName, empty));
            Assert.AreEqual(ConsoleControlLevel.ReportingOnly, connection.ApplicationSettings.ConsoleControlLevel);

            Update(connection, (LevelName, empty), (LegacyName, "True"));
            Assert.AreEqual(ConsoleControlLevel.ReportingOnly, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task ControlDisabledByAnOlderVersionAfterADowngradeStaysDisabled()
        {
            // The level was stored, then an older version, which only writes the switch, disabled control
            await StoreRawSettingsAsync((LevelName, "Full"), (LegacyName, "True"));

            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(ConsoleControlLevel.NoBackups, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [Test]
        public async Task ControlEnabledByAnOlderVersionAfterADowngradeIsEnabled()
        {
            await StoreRawSettingsAsync((LevelName, "ReportingOnly"), (LegacyName, "False"));

            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(ConsoleControlLevel.Full, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [TestCase("not-a-level", "True", ConsoleControlLevel.NoBackups)]
        [TestCase("not-a-level", "False", ConsoleControlLevel.Full)]
        [TestCase("2", "False", ConsoleControlLevel.Full)]
        public async Task AnUnknownStoredLevelFallsBackToTheSwitch(string level, string legacy, ConsoleControlLevel expected)
        {
            await StoreRawSettingsAsync((LevelName, level), (LegacyName, legacy));

            using var connection = await MakeConnectionAsync();
            Assert.AreEqual(expected, connection.ApplicationSettings.ConsoleControlLevel);
        }

        [TestCase("not-a-level")]
        [TestCase("2")]
        [TestCase("Full,NoProxy")]
        public async Task AnUnknownLevelIsRejectedAndNothingIsStored(string level)
        {
            using var connection = await MakeConnectionAsync();
            Update(connection, (LevelName, "NoProxy"));

            var ex = Assert.Throws<UserInformationException>(() => Update(connection, (LevelName, level), ("some-unrelated-setting", "value")));

            Assert.AreEqual("InvalidConsoleControlLevel", ex!.HelpID);
            Assert.AreEqual(ConsoleControlLevel.NoProxy, connection.ApplicationSettings.ConsoleControlLevel);
            Assert.IsNull(Stored(connection, "some-unrelated-setting"));
        }
    }
}
