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
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Duplicati.Library.AutoUpdater;
using Duplicati.Library.RestAPI.Database;
using Duplicati.Library.SQLiteHelper;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The hash of the server password: a new one is made with the current number of iterations,
/// and one stored with fewer is still accepted and is replaced when the password is given
/// </summary>
[TestFixture]
public class ServerPasswordHashTests
{
    /// <summary>
    /// The number of iterations of the hashes stored by earlier versions
    /// </summary>
    private const int EarlierIterations = 10000;

    /// <summary>
    /// The number of iterations of a new hash
    /// </summary>
    private const int CurrentIterations = 600000;

    private const string Password = "correct horse battery staple";

    private string _dataFolder = null!;
    private Connection _connection = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        _dataFolder = Path.Combine(Path.GetTempPath(), $"duplicati-password-hash-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dataFolder);

        var databasePath = Path.Combine(_dataFolder, DataFolderManager.SERVER_DATABASE_FILENAME);
        var database = await SQLiteLoader.LoadConnectionAsync(databasePath).ConfigureAwait(false);
        DatabaseUpgrader.UpgradeDatabase(database, databasePath, typeof(DatabaseSchemaMarker));
        _connection = new Connection(database, true, null, _dataFolder, () => { });
    }

    [TearDown]
    public void TearDown()
    {
        _connection.Dispose();
        try
        {
            Directory.Delete(_dataFolder, true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>
    /// Makes the hash an earlier version would have stored for the password
    /// </summary>
    private static PbkdfConfig CreateEarlierHash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(32);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, EarlierIterations, HashAlgorithmName.SHA256, 32);
        return new PbkdfConfig("PBKDF2", 1, Convert.ToBase64String(salt), EarlierIterations, "SHA256", Convert.ToBase64String(hash));
    }

    /// <summary>
    /// Stores the server settings as an earlier version left them
    /// </summary>
    private void StoreServerSettings(PbkdfConfig hash, string? legacySalt)
    {
        string[] replaced = [ServerSettings.CONST.PBKDF_CONFIG, ServerSettings.CONST.SERVER_PASSPHRASE_SALT];
        var values = _connection.GetSettings(Connection.SERVER_SETTINGS_ID)
            .Where(x => !replaced.Contains(x.Name))
            .Append(new Setting { Filter = "", Name = ServerSettings.CONST.PBKDF_CONFIG, Value = JsonSerializer.Serialize(hash) });
        if (legacySalt != null)
            values = values.Append(new Setting { Filter = "", Name = ServerSettings.CONST.SERVER_PASSPHRASE_SALT, Value = legacySalt });

        _connection.SetSettings(values.Cast<ISetting>().ToList(), Connection.SERVER_SETTINGS_ID, null);
        _connection.ApplicationSettings.ReloadSettings();
    }

    /// <summary>
    /// Reads the stored hash from the database, not from the settings in memory
    /// </summary>
    private PbkdfConfig ReadStoredHash()
        => JsonSerializer.Deserialize<PbkdfConfig>(
            _connection.GetSettings(Connection.SERVER_SETTINGS_ID).Single(x => x.Name == ServerSettings.CONST.PBKDF_CONFIG).Value ?? "")!;

    [Test]
    public void NewPasswordIsHashedWithTheCurrentIterations()
    {
        _connection.ApplicationSettings.SetWebserverPassword(Password);

        var stored = ReadStoredHash();
        Assert.That(stored.Iterations, Is.EqualTo(CurrentIterations));
        Assert.That(stored.IsWeakerThanCurrent, Is.False);
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password), Is.True);
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password + "x"), Is.False);
        Assert.That(ReadStoredHash(), Is.EqualTo(stored), "A current hash is not replaced");
    }

    [Test]
    public void EarlierHashIsAcceptedAndReplaced()
    {
        var earlier = CreateEarlierHash(Password);
        StoreServerSettings(earlier, null);

        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password), Is.True);

        var stored = ReadStoredHash();
        Assert.That(stored.Iterations, Is.EqualTo(CurrentIterations));
        Assert.That(stored.Salt, Is.Not.EqualTo(earlier.Salt));
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password), Is.True, "The replaced hash accepts the password");
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password + "x"), Is.False);
    }

    [Test]
    public void EarlierHashIsKeptWhenThePasswordIsWrong()
    {
        var earlier = CreateEarlierHash(Password);
        StoreServerSettings(earlier, null);

        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password + "x"), Is.False);
        Assert.That(ReadStoredHash(), Is.EqualTo(earlier));
    }

    [Test]
    public void EarlierHashWithLegacySaltIsAcceptedAndReplaced()
    {
        // Before the PBKDF hash, the stored password was the SHA-256 of the password and a salt.
        // An upgraded installation keeps the salt, and the PBKDF hash is made from that value.
        var legacySalt = RandomNumberGenerator.GetBytes(32);
        var prepared = Convert.ToBase64String(SHA256.HashData([.. Encoding.UTF8.GetBytes(Password), .. legacySalt]));
        StoreServerSettings(CreateEarlierHash(prepared), Convert.ToBase64String(legacySalt));

        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password), Is.True);
        Assert.That(ReadStoredHash().Iterations, Is.EqualTo(CurrentIterations));

        // The salt is kept, so the password still works after the settings are read again
        _connection.ApplicationSettings.ReloadSettings();
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(Password), Is.True);
        Assert.That(_connection.ApplicationSettings.VerifyWebserverPassword(prepared), Is.False);
    }

    [Test]
    public void RandomValuesKeepTheEarlierIterations()
    {
        // The refresh token nonce is hashed on every token refresh, and existing tokens hold a hash made with this count
        Assert.That(PbkdfConfig.Default.Iterations, Is.EqualTo(EarlierIterations));
    }

    [Test]
    public void StoredHashHasNoExtraFields()
    {
        var json = JsonSerializer.Serialize(PbkdfConfig.CreatePBKDF2(Password));
        Assert.That(json, Does.Not.Contain(nameof(PbkdfConfig.IsWeakerThanCurrent)));
    }
}
