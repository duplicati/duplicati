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
using System.Threading.Tasks;
using Duplicati.Library.RestAPI;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serializable;
using Duplicati.Server.Serialization;
using Duplicati.Server.Serialization.Interface;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;
using Backup = Duplicati.Server.Database.Backup;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    public class ImportExportTests : BasicSetupHelper
    {
        private string serverDatafolder = null!; // Set in OneTimeSetUp

        [OneTimeSetUp]
        public void Setup()
        {
            this.serverDatafolder = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
            Directory.CreateDirectory(this.serverDatafolder);
        }

        [OneTimeTearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(this.serverDatafolder, true);
            }
            catch
            {
                // If there's an exception, let the OS deal with cleaning up the temp folder.
            }
        }

        private IBackup CreateBackup(string name, string username, string password, Dictionary<string, string> metadata)
        {
            return new Backup
            {
                Description = "Mock Backup Description",
                Filters = new IFilter[0],
                ID = "1",
                Metadata = metadata,
                Name = name,
                Settings = new[] { new Setting { Name = "passphrase", Value = "12345" } },
                Sources = new[] { "Mock Backup Source" },
                Tags = new[] { "Tags" },
                TargetURL = $"file:///mock_backup_target?auth-username={username}&auth-password={password}"
            };
        }

        [Test]
        [Category("ImportExport")]
        [TestCase(true)]
        [TestCase(false)]
        public void ExportToJSONEncoding(bool removePasswords)
        {
            Dictionary<string, string?> advancedOptions = new Dictionary<string, string?> { { "server-datafolder", this.serverDatafolder } };

            string usernameKey = "auth-username";
            string passwordKey = "auth-password";
            string username = @"user%40email.com";
            string password = @"abcde12345!@#$%/\";

            IBackup backup = this.CreateBackup("backup", username, password, new Dictionary<string, string>());
            if (removePasswords)
            {
                BackupImportExportHandler.RemovePasswords(backup);
            }

            Assert.That(backup.TargetURL, Does.Contain($"{usernameKey}={username}"));
            if (removePasswords)
            {
                Assert.That(backup.TargetURL, Does.Not.Contain(passwordKey));
                Assert.That(backup.TargetURL, Does.Not.Contain(password));
            }
            else
            {
                Assert.That(backup.TargetURL, Does.Contain(passwordKey));
                Assert.That(backup.TargetURL, Does.Contain(password));
            }

            byte[] jsonByteArray;
            using (var con = Program.GetDatabaseConnection(new ApplicationSettings(), advancedOptions, true, false))
                jsonByteArray = BackupImportExportHandler.ExportToJSON(con, backup, null!); // No passphrase on purpose: an unencrypted export

            // The username should not have the '%40' converted to '@' since the import code
            // cannot handle it (see issue #3619).
            string json = System.Text.Encoding.Default.GetString(jsonByteArray);
            Assert.That(json, Does.Not.Contain("user@email.com"));

            ImportExportStructure importedConfiguration = Serializer.Deserialize<ImportExportStructure>(new StreamReader(new MemoryStream(jsonByteArray)))
                ?? throw new InvalidOperationException("The export did not deserialize");
            Assert.AreEqual(backup.Description, importedConfiguration.Backup.Description);
            Assert.AreEqual(backup.Name, importedConfiguration.Backup.Name);
            Assert.AreEqual(backup.TargetURL, importedConfiguration.Backup.TargetURL);
        }

        /// <summary>
        /// The external ID of a backup is what a console finds the backups it manages by, so it is
        /// returned with the backup, but a copy of the backup does not get it
        /// </summary>
        [Test]
        [Category("ImportExport")]
        public async Task TheExternalIdIsReadButNotCopiedAsync()
        {
            const string externalId = "backupconfig:1";
            using var con = await SQLiteLoader.LoadConnectionAsync().ConfigureAwait(false);
            await SQLiteLoader.OpenDatabaseAsync(con, ":memory:", null).ConfigureAwait(false);
            DatabaseUpgrader.UpgradeDatabase(con, ":memory:", typeof(Library.RestAPI.Database.DatabaseSchemaMarker));
            using var connection = new Connection(con, true, null, this.serverDatafolder, null);

            var managed = (Backup)this.CreateBackup("managed", "user", "password", new Dictionary<string, string>());
            managed.ID = null;
            managed.ExternalID = externalId;
            connection.AddOrUpdateBackupAndSchedule(managed, null);

            // Fails the test with a clear message if a backup has no ID or is not in the database
            IBackup Stored(string? id)
                => connection.GetBackup(id ?? throw new InvalidOperationException("The backup has no ID"))
                    ?? throw new InvalidOperationException($"The backup {id} was not found");

            var stored = Stored(managed.ID);
            Assert.AreEqual(externalId, stored.ExternalID);
            Assert.AreEqual(externalId, connection.Backups[0].ExternalID);

            var exported = connection.PrepareBackupForExport(stored);
            Assert.IsNull(exported.Backup.ExternalID);

            // A file can have it, such as one that is written for a copy of the backup
            exported.Backup.ExternalID = externalId;
            exported.Backup.Name = "copy";
            var file = Path.Combine(this.serverDatafolder, Path.GetRandomFileName());
            File.WriteAllBytes(file, BackupImportExportHandler.ExportToJSON(exported, null!)); // No passphrase on purpose: an unencrypted export
            BackupImportExportHandler.ImportBackup(connection, file, false, () => null!); // An unencrypted file asks for no password
            Assert.AreEqual(2, connection.Backups.Length);
            Assert.IsNull(Stored(connection.Backups[1].ID).ExternalID, "The copy does not have an ID");
            Assert.AreEqual(externalId, Stored(managed.ID).ExternalID, "The existing backup keeps the ID");
        }

        [Test]
        [Category("ImportExport")]
        public async Task RoundTripAsync()
        {
            var metadata = new Dictionary<string, string> { { "SourceFilesCount", "1" } };
            var advancedOptions = new Dictionary<string, string?> { { "server-datafolder", this.serverDatafolder } };

            var dbpath = Path.Combine(this.serverDatafolder, Library.AutoUpdater.DataFolderManager.SERVER_DATABASE_FILENAME);
            if (File.Exists(dbpath))
                File.Delete(dbpath);

            var con = await SQLiteLoader.LoadConnectionAsync().ConfigureAwait(false);
            await SQLiteLoader.OpenDatabaseAsync(con, dbpath, null).ConfigureAwait(false);
            DatabaseUpgrader.UpgradeDatabase(con, dbpath, typeof(Library.RestAPI.Database.DatabaseSchemaMarker));

            using (var connection = new Connection(con, true, null, this.serverDatafolder, null))
            {
                // Unencrypted file, don't import metadata.
                string unencryptedWithoutMetadata = Path.Combine(this.serverDatafolder, Path.GetRandomFileName());
                File.WriteAllBytes(unencryptedWithoutMetadata, BackupImportExportHandler.ExportToJSON(connection, this.CreateBackup("unencrypted without metadata", "user", "password", metadata), null!)); // No passphrase on purpose: an unencrypted export
                BackupImportExportHandler.ImportBackup(connection, unencryptedWithoutMetadata, false, () => null!); // An unencrypted file asks for no password
                Assert.AreEqual(1, connection.Backups.Length);
                Assert.AreEqual(0, connection.Backups[0].Metadata!.Count); // An imported backup always has a metadata dictionary

                // Unencrypted file, import metadata.
                string unencryptedWithMetadata = Path.Combine(this.serverDatafolder, Path.GetRandomFileName());
                File.WriteAllBytes(unencryptedWithMetadata, BackupImportExportHandler.ExportToJSON(connection, this.CreateBackup("unencrypted with metadata", "user", "password", metadata), null!)); // No passphrase on purpose: an unencrypted export
                BackupImportExportHandler.ImportBackup(connection, unencryptedWithMetadata, true, () => null!); // An unencrypted file asks for no password
                Assert.AreEqual(2, connection.Backups.Length);
                Assert.AreEqual(metadata.Count, connection.Backups[1].Metadata!.Count); // An imported backup always has a metadata dictionary

                // Encrypted file, don't import metadata.
                string encryptedWithoutMetadata = Path.Combine(this.serverDatafolder, Path.GetRandomFileName());
                string passphrase = "abcde";
                File.WriteAllBytes(encryptedWithoutMetadata, BackupImportExportHandler.ExportToJSON(connection, this.CreateBackup("encrypted without metadata", "user", "password", metadata), passphrase));
                BackupImportExportHandler.ImportBackup(connection, encryptedWithoutMetadata, false, () => passphrase);
                Assert.AreEqual(3, connection.Backups.Length);
                Assert.AreEqual(0, connection.Backups[2].Metadata!.Count); // An imported backup always has a metadata dictionary

                // Encrypted file, import metadata.
                string encryptedWithMetadata = Path.Combine(this.serverDatafolder, Path.GetRandomFileName());
                File.WriteAllBytes(encryptedWithMetadata, BackupImportExportHandler.ExportToJSON(connection, this.CreateBackup("encrypted with metadata", "user", "password", metadata), passphrase));
                BackupImportExportHandler.ImportBackup(connection, encryptedWithMetadata, true, () => passphrase);
                Assert.AreEqual(4, connection.Backups.Length);
                Assert.AreEqual(metadata.Count, connection.Backups[3].Metadata!.Count); // An imported backup always has a metadata dictionary

                // Encrypted file, incorrect passphrase.
                Assert.Throws(Is.InstanceOf<Exception>(), () => BackupImportExportHandler.ImportBackup(connection, encryptedWithMetadata, true, () => passphrase + " "));
            }
        }
    }
}