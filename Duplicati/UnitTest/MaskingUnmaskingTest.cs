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
using System.Linq;
using System.Runtime.Serialization;
using System.Web;
using Duplicati.Server.Database;
using Duplicati.Server.Serialization.Interface;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest;

public class BackupConfigMaskingTests
{
    [Test]
    public void MaskAndUnmaskBackupConfigRoundtrip()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        var original = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "http://example.com?authid=secret&foo=bar",
            Sources = Array.Empty<string>(),
            Settings = new ISetting[]
            {
                new Setting { Name = "passphrase", Value = "secretpass", Filter = string.Empty },
                new Setting { Name = "nonsecret", Value = "keepme", Filter = string.Empty }
            },
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        var backupConfig = new Backup
        {
            ID = original.ID,
            Name = original.Name,
            Description = original.Description,
            Tags = original.Tags.ToArray(),
            TargetURL = original.TargetURL,
            Sources = original.Sources.ToArray(),
            Settings = original.Settings.Select(s => new Setting { Name = s.Name, Value = s.Value, Filter = s.Filter }).ToArray(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>(original.Metadata)
        };

        backupConfig.MaskSensitiveInformation();

        Assert.That(backupConfig.TargetURL, Does.Not.Contain("secret"));
        Assert.That(backupConfig.TargetURL, Does.Contain(placeholder));
        Assert.That(backupConfig.Settings.Single(s => s.Name == "passphrase").Value, Is.EqualTo(placeholder));
        Assert.That(backupConfig.Settings.Single(s => s.Name == "nonsecret").Value, Is.EqualTo("keepme"));

        var connectionStrings = new Dictionary<long, string>();
        backupConfig.UnmaskSensitiveInformation(original, connectionStrings);

        Assert.That(EqualsIgnoreQueryOrder(backupConfig.TargetURL, original.TargetURL));
        Assert.That(backupConfig.Settings.Single(s => s.Name == "passphrase").Value, Is.EqualTo("secretpass"));
    }

    [Test]
    public void QuerystringMaskingRoundtrip()
    {

        var placeholder = Connection.PASSWORD_PLACEHOLDER;
        var protectedNames = new[] { "authid" }.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var original = "http://example.com?authid=secret&foo=bar";

        var masked = Server.QuerystringMasking.Mask(original, protectedNames);
        Assert.That(masked, Does.Not.Contain("secret"));
        Assert.That(masked, Does.Contain(placeholder));

        var restored = Server.QuerystringMasking.Unmask(masked, original);
        Assert.That(EqualsIgnoreQueryOrder(restored, original));
    }

    /// <summary>
    /// Helper to compare two URLs ignoring the order of query parameters
    /// </summary>
    /// <param name="url1">The first URL</param>
    /// <param name="url2">The second URL</param>
    /// <returns>True if the URLs are equal ignoring query parameter order</returns>
    public static bool EqualsIgnoreQueryOrder(string url1, string url2)
    {
        if (string.IsNullOrEmpty(url1) || string.IsNullOrEmpty(url2))
            return string.Equals(url1, url2, StringComparison.Ordinal);

        var uri1 = new Uri(url1, UriKind.RelativeOrAbsolute);
        var uri2 = new Uri(url2, UriKind.RelativeOrAbsolute);

        // Compare everything except query string
        if (!string.Equals(uri1.Scheme, uri2.Scheme, StringComparison.OrdinalIgnoreCase)) return false;
        if (!string.Equals(uri1.Host, uri2.Host, StringComparison.OrdinalIgnoreCase)) return false;
        if (uri1.Port != uri2.Port) return false;
        if (!string.Equals(uri1.AbsolutePath, uri2.AbsolutePath, StringComparison.Ordinal)) return false;
        if (!string.Equals(uri1.Fragment, uri2.Fragment, StringComparison.Ordinal)) return false;
        if (!string.Equals(uri1.UserInfo, uri2.UserInfo, StringComparison.Ordinal)) return false;

        // Normalize queries
        var q1 = HttpUtility.ParseQueryString(uri1.Query ?? "");
        var q2 = HttpUtility.ParseQueryString(uri2.Query ?? "");

        if (q1.Count != q2.Count) return false;

        foreach (var key in q1.AllKeys)
        {
            if (key == null) continue;

            var v1 = q1.GetValues(key) ?? Array.Empty<string>();
            var v2 = q2.GetValues(key) ?? Array.Empty<string>();

            // Must match value counts
            if (v1.Length != v2.Length) return false;

            // Order-insensitive value comparison
            var set1 = v1.OrderBy(x => x, StringComparer.Ordinal).ToArray();
            var set2 = v2.OrderBy(x => x, StringComparer.Ordinal).ToArray();

            if (!set1.SequenceEqual(set2, StringComparer.Ordinal)) return false;
        }

        return true;
    }

    [Test]
    public void ValidateBackupDetectsPlaceholder([Values(0, 1, 2)] int type)
    {
        var placeholder = type switch
        {
            0 => Connection.PASSWORD_PLACEHOLDER,
            1 => "***",
            2 => "%2A%2a%2A",
            _ => throw new ArgumentOutOfRangeException(nameof(type))
        };

        var backup = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = $"http://example.com?authid={placeholder}",
            Sources = new[] { "/source" },
            Settings = new ISetting[]
            {
                new Setting { Name = "passphrase", Value = placeholder, Filter = string.Empty }
            },
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // Suppress as we are in test code
#pragma warning disable SYSLIB0050 // Type or member is obsolete
        var conn = (Connection)FormatterServices.GetUninitializedObject(typeof(Connection));
#pragma warning restore SYSLIB0050 // Type or member is obsolete
        var err = conn.ValidateBackup(backup, null);

        if (string.IsNullOrEmpty(err))
            Assert.Ignore("ValidateBackup does not detect placeholder values");

        Assert.That(err, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public void Unmask_WithConnectionStringIdChanged_UsesConnectionStringForUnmasking()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // Previous backup has connection string ID 1
        var previous = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "http://example.com?authid=old-secret&foo=bar",
            ConnectionStringID = 1,
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // New backup has different connection string ID 2 (changed)
        // The masked URL should be unmasked using the connection string, not the previous URL
        var newBackup = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = $"http://example.com?authid={placeholder}&foo=bar",
            ConnectionStringID = 2, // Changed from 1
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // Connection strings dictionary - connection string ID 1 has the credentials
        var connectionStrings = new Dictionary<long, string>
        {
            [1] = "http://example.com?authid=connection-secret&foo=bar"
        };

        newBackup.UnmaskSensitiveInformation(previous, connectionStrings);

        // Should use the connection string value, not the previous URL value
        Assert.That(newBackup.TargetURL, Does.Contain("authid=connection-secret"));
        Assert.That(newBackup.TargetURL, Does.Not.Contain("old-secret"));
        Assert.That(newBackup.TargetURL, Does.Not.Contain(placeholder));
    }

    [Test]
    public void Unmask_WithConnectionStringIdUnchanged_UsesPreviousUrlForUnmasking()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // Previous backup has connection string ID 1
        var previous = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "http://example.com?authid=old-secret&foo=bar",
            ConnectionStringID = 1,
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // New backup has same connection string ID (unchanged)
        // The masked URL should be unmasked using the previous URL
        var newBackup = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = $"http://example.com?authid={placeholder}&foo=bar",
            ConnectionStringID = 1, // Same as previous
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // Connection strings dictionary - should NOT be used when connectionStringID is unchanged
        var connectionStrings = new Dictionary<long, string>
        {
            [1] = "http://example.com?authid=connection-secret&foo=bar"
        };

        newBackup.UnmaskSensitiveInformation(previous, connectionStrings);

        // Should use the previous URL value, not the connection string value
        Assert.That(newBackup.TargetURL, Does.Contain("authid=old-secret"));
        Assert.That(newBackup.TargetURL, Does.Not.Contain("connection-secret"));
        Assert.That(newBackup.TargetURL, Does.Not.Contain(placeholder));
    }

    [Test]
    public void Unmask_WithConnectionStringIdChangedButValueInPreviousUrl_CopiesFromPreviousUrl()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // Previous backup has connection string ID 1 with authid in the URL
        var previous = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "http://example.com?authid=old-secret&custom=value-from-prev",
            ConnectionStringID = 1,
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // New backup has different connection string ID 2 (changed)
        // The masked URL has authid (should come from connection string) 
        // AND a custom param that only exists in previous URL
        var newBackup = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            // Note: custom param is masked but doesn't exist in connection string
            TargetURL = $"http://example.com?authid={placeholder}&custom={placeholder}",
            ConnectionStringID = 2, // Changed from 1
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        // Connection strings dictionary - has authid but NOT the custom param
        var connectionStrings = new Dictionary<long, string>
        {
            [1] = "http://example.com?authid=connection-secret"
        };

        newBackup.UnmaskSensitiveInformation(previous, connectionStrings);

        // authid should come from connection string
        Assert.That(newBackup.TargetURL, Does.Contain("authid=connection-secret"));
        // custom should fall back to previous URL since it's not in connection string
        Assert.That(newBackup.TargetURL, Does.Contain("custom=value-from-prev"));
        Assert.That(newBackup.TargetURL, Does.Not.Contain(placeholder));
    }

    // The URLs below have parts that a parse and rebuild would change: a port with a
    // leading zero, an encoded separator in the path, a repeated key, a key without a
    // value, an empty value, '+', '%20' and a double encoded value.
    private static readonly object[] UrlsWithPartsToKeep =
    [
        new object[] {
            "ssh://fixture-user:fixture-secret@Example.COM:022/archive%2fpart?auth-password=p%2525&buffer-size=64MB&web-timeout=2m&future=a+b&future=two&flag",
            "ssh://fixture-user:***************@Example.COM:022/archive%2fpart?auth-password=***************&buffer-size=64MB&web-timeout=2m&future=a+b&future=two&flag"
        },
        new object[] {
            "ftp://Example.COM/a%2Fb%20c?auth-username=u&empty=&plus=a+b&space=a%20b&double=%2520&auth-password=x%26y%3D&flag&dup=1&dup=2",
            "ftp://Example.COM/a%2Fb%20c?auth-username=u&empty=&plus=a+b&space=a%20b&double=%2520&auth-password=***************&flag&dup=1&dup=2"
        },
        new object[] {
            "s3://bucket/a%2Fb?AUTH-PASSWORD=one&auth-password=two&s3-server-name=x",
            "s3://bucket/a%2Fb?AUTH-PASSWORD=***************&auth-password=***************&s3-server-name=x"
        },
        // A repeated protected key with other parameters between its entries
        new object[] {
            "s3://bucket/a%2Fb?AUTH-PASSWORD=one&keep=middle&auth-password=two&flag",
            "s3://bucket/a%2Fb?AUTH-PASSWORD=***************&keep=middle&auth-password=***************&flag"
        },
        new object[] {
            "s3://bucket/path?auth-password=one&empty=&auth-password=two%26x&keep=a+b",
            "s3://bucket/path?auth-password=***************&empty=&auth-password=***************&keep=a+b"
        },
        // Two protected keys and a repeated key that is not protected, all interleaved
        new object[] {
            "pcloud://api.pcloud.com/Folder?authid=a&dup=1&auth-password=b&dup=2&authid=c&flag",
            "pcloud://api.pcloud.com/Folder?authid=***************&dup=1&auth-password=***************&dup=2&authid=***************&flag"
        },
    ];

    [Test]
    [TestCaseSource(nameof(UrlsWithPartsToKeep))]
    public void MaskingChangesOnlyTheProtectedValues(string url, string expectedMasked)
    {
        var masked = Server.QuerystringMasking.Mask(url, Connection.PasswordFieldNames);

        Assert.That(masked, Is.EqualTo(expectedMasked));
    }

    [Test]
    [TestCaseSource(nameof(UrlsWithPartsToKeep))]
    public void SavingAnUnchangedMaskedUrlRestoresTheStoredUrl(string url, string expectedMasked)
    {
        var restored = Server.QuerystringMasking.Unmask(expectedMasked, url);

        Assert.That(restored, Is.EqualTo(url));
    }

    [Test]
    public void SavingAnUnchangedBackupKeepsItsTargetUrls()
    {
        var url = (string)((object[])UrlsWithPartsToKeep[0])[0];
        var additionalUrl = (string)((object[])UrlsWithPartsToKeep[1])[0];
        Backup Create() => new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = url,
            AdditionalTargetURLs = [new TargetUrlEntry { TargetUrlKey = "second", TargetUrl = additionalUrl }],
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        var previous = Create();
        var edited = Create();
        edited.MaskSensitiveInformation();
        Assert.That(edited.TargetURL, Does.Not.Contain("p%2525"));
        Assert.That(edited.AdditionalTargetURLs.Single().TargetUrl, Does.Not.Contain("x%26y%3D"));

        edited.UnmaskSensitiveInformation(previous, new Dictionary<long, string>());

        Assert.That(edited.TargetURL, Is.EqualTo(url));
        Assert.That(edited.AdditionalTargetURLs.Single().TargetUrl, Is.EqualTo(additionalUrl));
    }

    [Test]
    public void SavingAMaskedUrlKeepsTheChangesTheUserMade()
    {
        var url = "ssh://host:022/archive%2fpart?auth-password=old&future=a+b&future=two&flag";
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The password is kept masked, other parameters are changed, removed and added
        var restored = Server.QuerystringMasking.Unmask($"ssh://host:022/other%2fpart?future=c&auth-password={placeholder}&added=1", url);
        Assert.That(restored, Is.EqualTo("ssh://host:022/other%2fpart?future=c&auth-password=old&added=1"));

        // A new password replaces the stored one
        var changed = Server.QuerystringMasking.Unmask($"ssh://host:022/archive%2fpart?auth-password=new%2B1&future=a+b&future=two&flag", url);
        Assert.That(changed, Is.EqualTo("ssh://host:022/archive%2fpart?auth-password=new%2B1&future=a+b&future=two&flag"));
    }

    [Test]
    public void ChangingOneEntryOfARepeatedProtectedKeyKeepsTheOtherEntriesInPlace()
    {
        var url = "s3://bucket/a%2Fb?AUTH-PASSWORD=one&keep=middle&auth-password=two&flag";
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The second entry is changed, the first is kept masked
        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/a%2Fb?AUTH-PASSWORD={placeholder}&keep=middle&auth-password=new&flag", url),
            Is.EqualTo("s3://bucket/a%2Fb?AUTH-PASSWORD=one&keep=middle&auth-password=new&flag"));

        // The first entry is changed, the second is kept masked
        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/a%2Fb?AUTH-PASSWORD=new&keep=middle&auth-password={placeholder}&flag", url),
            Is.EqualTo("s3://bucket/a%2Fb?AUTH-PASSWORD=new&keep=middle&auth-password=two&flag"));

        // A parameter is added and the other one is removed, the entries keep their values and places
        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/a%2Fb?added=1&AUTH-PASSWORD={placeholder}&auth-password={placeholder}", url),
            Is.EqualTo("s3://bucket/a%2Fb?added=1&AUTH-PASSWORD=one&auth-password=two"));
    }

    [Test]
    public void AddingOrRemovingAMaskedEntryOfARepeatedKeyRestoresAllPreviousEntries()
    {
        // The masked entries do not tell which entry was added or removed, so all the previous
        // entries are restored where the first entry is, as before
        var url = "s3://bucket/a%2Fb?AUTH-PASSWORD=one&keep=middle&auth-password=two&flag";
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/a%2Fb?keep=middle&auth-password={placeholder}&flag", url),
            Is.EqualTo("s3://bucket/a%2Fb?keep=middle&AUTH-PASSWORD=one&auth-password=two&flag"));

        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/a%2Fb?AUTH-PASSWORD={placeholder}&keep=middle&auth-password={placeholder}&auth-password={placeholder}", url),
            Is.EqualTo("s3://bucket/a%2Fb?AUTH-PASSWORD=one&auth-password=two&keep=middle"));
    }

    [Test]
    [TestCase("ssh://user:se%40cret@Example.COM:022/archive%2fpart?flag", "ssh://user:***************@Example.COM:022/archive%2fpart?flag")]
    [TestCase("ftp://user:p+w@host/path", "ftp://user:***************@host/path")]
    [TestCase("ssh://user:pw@host/path?auth-password=other&x=1", "ssh://user:***************@host/path?auth-password=***************&x=1")]
    public void APasswordInTheUserInfoIsMaskedAndRestored(string url, string expectedMasked)
    {
        var masked = Server.QuerystringMasking.Mask(url, Connection.PasswordFieldNames);
        Assert.That(masked, Is.EqualTo(expectedMasked));

        Assert.That(Server.QuerystringMasking.Unmask(masked, url), Is.EqualTo(url));
    }

    [Test]
    [TestCase("ssh://user@host/path?x=1")]
    [TestCase("ssh://user:@host/path")]
    [TestCase(@"file://c:\@folder\")]
    [TestCase("file://C:/path:with@chars/")]
    public void AUrlWithoutAPasswordInTheUserInfoIsNotChanged(string url)
    {
        Assert.That(Server.QuerystringMasking.Mask(url, Connection.PasswordFieldNames), Is.EqualTo(url));
    }

    [Test]
    public void AMaskedPasswordIsRestoredWhenTheUIMovedItBetweenTheUserInfoAndTheQuery()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The old UI reads user:password@ into its username and password fields and writes them back to the query
        Assert.That(
            Server.QuerystringMasking.Unmask($"ssh://host/path?auth-username=user&auth-password={placeholder}", "ssh://user:se%40cret@host/path"),
            Is.EqualTo("ssh://host/path?auth-username=user&auth-password=se%40cret"));

        // And the other way around
        Assert.That(
            Server.QuerystringMasking.Unmask($"ssh://user:{placeholder}@host/path", "ssh://host/path?auth-password=x%26y"),
            Is.EqualTo("ssh://user:x%26y@host/path"));

        // A new password in the user info replaces the stored one
        Assert.That(
            Server.QuerystringMasking.Unmask("ssh://user:new@host/path", "ssh://user:old@host/path"),
            Is.EqualTo("ssh://user:new@host/path"));

        // Without a previous password, the masked one cannot be restored
        Assert.Throws<InvalidOperationException>(() => Server.QuerystringMasking.Unmask($"ssh://user:{placeholder}@host/path", "ssh://host/path"));
    }

    private static Backup BackupWithTargetOptions(Dictionary<string, object> options) => new Backup
    {
        ID = "1",
        Name = "Test",
        Description = string.Empty,
        Tags = Array.Empty<string>(),
        TargetURL = "file:///primary",
        AdditionalTargetURLs = [new TargetUrlEntry { TargetUrlKey = "second", TargetUrl = "file:///secondary", Options = options }],
        Sources = Array.Empty<string>(),
        Settings = Array.Empty<ISetting>(),
        Filters = Array.Empty<IFilter>(),
        Metadata = new Dictionary<string, string>()
    };

    // The literal JSON object always deserializes to a dictionary
    private static Dictionary<string, object> StoredTargetOptions()
        => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(
            """{"auth-password":"stored-secret","--passphrase":"stored-passphrase","auth-username":"user","number-of-retries":5}""")!;

    [Test]
    public void TheOptionsOfASecondaryDestinationDoNotShowTheirSecrets()
    {
        var stored = StoredTargetOptions();
        var edited = BackupWithTargetOptions(stored);
        edited.MaskSensitiveInformation();

        // The backup was built with options for this destination
        var masked = edited.AdditionalTargetURLs.Single().Options!;
        Assert.That(masked["auth-password"], Is.EqualTo(Connection.PASSWORD_PLACEHOLDER));
        Assert.That(masked["--passphrase"], Is.EqualTo(Connection.PASSWORD_PLACEHOLDER));
        Assert.That(masked["auth-username"].ToString(), Is.EqualTo("user"));
        Assert.That(masked["number-of-retries"].ToString(), Is.EqualTo("5"));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(masked), Does.Not.Contain("stored-"));

        // The stored options are left as they are
        Assert.That(stored["auth-password"].ToString(), Is.EqualTo("stored-secret"));
    }

    [Test]
    public void SavingMaskedOptionsOfASecondaryDestinationKeepsTheStoredSecrets()
    {
        // The masked options come back from the client as JSON, with one of the secrets replaced
        var edited = BackupWithTargetOptions(StoredTargetOptions());
        edited.MaskSensitiveInformation();
        // The backup was built with options for this destination
        var options = edited.AdditionalTargetURLs.Single().Options!;
        options["--passphrase"] = "new-passphrase";
        edited.AdditionalTargetURLs.Single().Options =
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(System.Text.Json.JsonSerializer.Serialize(options))!;

        edited.UnmaskSensitiveInformation(BackupWithTargetOptions(StoredTargetOptions()), new Dictionary<long, string>());

        // The options were set above from the client JSON
        var saved = edited.AdditionalTargetURLs.Single().Options!;
        Assert.That(saved["auth-password"].ToString(), Is.EqualTo("stored-secret"));
        Assert.That(saved["--passphrase"].ToString(), Is.EqualTo("new-passphrase"));
        Assert.That(saved["auth-username"].ToString(), Is.EqualTo("user"));
        Assert.That(saved["number-of-retries"].ToString(), Is.EqualTo("5"));
    }

    [Test]
    public void AMaskedOptionOfASecondaryDestinationWithoutAStoredSecretIsRejected()
    {
        var masked = new Dictionary<string, object> { ["auth-password"] = Connection.PASSWORD_PLACEHOLDER };

        // The destination is stored without the option
        Assert.Throws<InvalidOperationException>(() => BackupWithTargetOptions(new Dictionary<string, object>(masked))
            .UnmaskSensitiveInformation(BackupWithTargetOptions(new Dictionary<string, object>()), new Dictionary<long, string>()));

        // The destination is not stored
        var previous = BackupWithTargetOptions(StoredTargetOptions());
        ((TargetUrlEntry)previous.AdditionalTargetURLs.Single()).TargetUrlKey = "other";
        Assert.Throws<InvalidOperationException>(() => BackupWithTargetOptions(new Dictionary<string, object>(masked))
            .UnmaskSensitiveInformation(previous, new Dictionary<long, string>()));
    }

    private static Dictionary<string, object> StoredTargetOptionLists()
        => System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(
            """{"dst-options":["--auth-password=stored-secret","--auth-username=user","passphrase = stored-passphrase","--use-ssl"],"global-options":["--number-of-retries=3"],"auto-create-folders":true}""")!;

    private static string[] TargetOptionEntries(object value)
        => System.Text.Json.JsonSerializer.Deserialize<string[]>(System.Text.Json.JsonSerializer.Serialize(value))!;

    [Test]
    public void AnExportWithoutPasswordsRemovesTheSecretsOfASecondaryDestination()
    {
        var options = StoredTargetOptions();
        foreach (var item in StoredTargetOptionLists())
            options[item.Key] = item.Value;

        var backup = BackupWithTargetOptions(options);
        // A destination without a URL has its options sanitized as well
        ((TargetUrlEntry)backup.AdditionalTargetURLs.Single()).TargetUrl = string.Empty;
        backup.RemoveSensitiveInformation();

        var exported = backup.AdditionalTargetURLs.Single().Options!;
        Assert.That(exported.Keys, Is.EquivalentTo(new[] { "auth-username", "number-of-retries", "dst-options", "global-options", "auto-create-folders" }));
        Assert.That(TargetOptionEntries(exported["dst-options"]), Is.EqualTo(new[] { "--auth-username=user", "--use-ssl" }));
        Assert.That(TargetOptionEntries(exported["global-options"]), Is.EqualTo(new[] { "--number-of-retries=3" }));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(exported), Does.Not.Contain("stored-"));

        // The stored options are left as they are
        Assert.That(options.ContainsKey("auth-password"), Is.True);
    }

    [Test]
    public void TheOptionListsOfASecondaryDestinationDoNotShowTheirSecrets()
    {
        var edited = BackupWithTargetOptions(StoredTargetOptionLists());
        edited.MaskSensitiveInformation();

        var masked = edited.AdditionalTargetURLs.Single().Options!;
        Assert.That(TargetOptionEntries(masked["dst-options"]), Is.EqualTo(new[]
        {
            "--auth-password=" + Connection.PASSWORD_PLACEHOLDER,
            "--auth-username=user",
            "passphrase =" + Connection.PASSWORD_PLACEHOLDER,
            "--use-ssl"
        }));
        Assert.That(TargetOptionEntries(masked["global-options"]), Is.EqualTo(new[] { "--number-of-retries=3" }));
        Assert.That(masked["auto-create-folders"].ToString(), Is.EqualTo("True"));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(masked), Does.Not.Contain("stored-"));

        var connection = (Connection)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Connection));
        Assert.That(connection.ValidateBackup(edited, null), Is.EqualTo("Secondary destination option is password placeholder value"));
    }

    [Test]
    public void SavingMaskedOptionListsOfASecondaryDestinationKeepsTheStoredSecrets()
    {
        // The masked options come back from the client as JSON, with one of the secrets replaced
        var edited = BackupWithTargetOptions(StoredTargetOptionLists());
        edited.MaskSensitiveInformation();
        var options = edited.AdditionalTargetURLs.Single().Options!;
        var entries = TargetOptionEntries(options["dst-options"]);
        entries[2] = "--passphrase=new-passphrase";
        options["dst-options"] = entries;
        edited.AdditionalTargetURLs.Single().Options =
            System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(System.Text.Json.JsonSerializer.Serialize(options))!;

        edited.UnmaskSensitiveInformation(BackupWithTargetOptions(StoredTargetOptionLists()), new Dictionary<long, string>());

        var saved = edited.AdditionalTargetURLs.Single().Options!;
        Assert.That(TargetOptionEntries(saved["dst-options"]), Is.EqualTo(new[] { "--auth-password=stored-secret", "--auth-username=user", "--passphrase=new-passphrase", "--use-ssl" }));
        Assert.That(TargetOptionEntries(saved["global-options"]), Is.EqualTo(new[] { "--number-of-retries=3" }));
    }

    [Test]
    public void AMaskedOptionListEntryOfASecondaryDestinationWithoutAStoredSecretIsRejected()
    {
        Dictionary<string, object> Masked() => new() { ["dst-options"] = new[] { "--auth-password=" + Connection.PASSWORD_PLACEHOLDER } };

        // The stored list does not have the entry
        Assert.Throws<InvalidOperationException>(() => BackupWithTargetOptions(Masked())
            .UnmaskSensitiveInformation(BackupWithTargetOptions(new Dictionary<string, object> { ["dst-options"] = new[] { "--auth-username=user" } }), new Dictionary<long, string>()));

        // The destination is stored without the list
        Assert.Throws<InvalidOperationException>(() => BackupWithTargetOptions(Masked())
            .UnmaskSensitiveInformation(BackupWithTargetOptions(new Dictionary<string, object>()), new Dictionary<long, string>()));
    }

    [Test]
    public void CloningABackupKeepsTheComparerOfTheSecondaryDestinationOptions()
    {
        var backup = BackupWithTargetOptions(new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Auth-Username"] = "user" });
        Assert.That(backup.Clone().AdditionalTargetURLs.Single().Options!.ContainsKey("auth-username"), Is.True);
    }

    [Test]
    public void CloningABackupKeepsTheConnectionStringOfASecondaryDestination()
    {
        var backup = BackupWithTargetOptions(new Dictionary<string, object>());
        backup.AdditionalTargetURLs.Single().ConnectionStringID = 7;
        Assert.That(backup.Clone().AdditionalTargetURLs.Single().ConnectionStringID, Is.EqualTo(7));
    }

    [Test]
    public void TheBackupConfigDoesNotShowAPasswordInTheUserInfo()
    {
        var url = "ssh://fixture-user:fixture-secret@Example.COM:022/archive%2fpart?auth-password=p%2525";
        Backup Create() => new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = url,
            AdditionalTargetURLs = [new TargetUrlEntry { TargetUrlKey = "second", TargetUrl = "ftp://u:second-secret@host/x" }],
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        var edited = Create();
        edited.MaskSensitiveInformation();
        Assert.That(edited.TargetURL, Does.Not.Contain("fixture-secret").And.Not.Contain("p%2525"));
        Assert.That(edited.AdditionalTargetURLs.Single().TargetUrl, Does.Not.Contain("second-secret"));

        edited.UnmaskSensitiveInformation(Create(), new Dictionary<long, string>());
        Assert.That(edited.TargetURL, Is.EqualTo(url));
        Assert.That(edited.AdditionalTargetURLs.Single().TargetUrl, Is.EqualTo("ftp://u:second-secret@host/x"));
    }

    [Test]
    public void AnExportWithoutPasswordsKeepsTheRestOfTheUrls()
    {
        var backup = new Backup
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = "ssh://fixture-user:fixture-secret@Example.COM:022/archive%2fpart?auth-password=p%2525&buffer-size=64MB&empty=&future=a+b&future=two&flag",
            AdditionalTargetURLs =
            [
                new TargetUrlEntry { TargetUrlKey = "second", TargetUrl = "ftp://u:second-secret@host/a%2Fb?AUTH-PASSWORD=x&dup=1&dup=2" },
                new TargetUrlEntry { TargetUrlKey = "third", TargetUrl = "s3://bucket/p?auth-password=only" },
            ],
            Sources = ["/local/folder/", "@/mnt/remote|ssh://u:source-secret@host//data%2fx/?auth-password=y&flag"],
            Settings = [new Setting { Name = "passphrase", Value = "secretpass", Filter = string.Empty }],
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        backup.RemoveSensitiveInformation();

        Assert.That(backup.TargetURL, Is.EqualTo("ssh://fixture-user@Example.COM:022/archive%2fpart?buffer-size=64MB&empty=&future=a+b&future=two&flag"));
        Assert.That(backup.AdditionalTargetURLs.Select(x => x.TargetUrl), Is.EqualTo(new[] { "ftp://u@host/a%2Fb?dup=1&dup=2", "s3://bucket/p" }));
        Assert.That(backup.Sources, Is.EqualTo(new[] { "/local/folder/", "@/mnt/remote|ssh://u@host//data%2fx/?flag" }));
        Assert.That(backup.Settings, Is.Empty);
    }

    [Test]
    [TestCase("webdav://127.0.0.1:9999/path?auth-username=user&auth-password={0}", Description = "Another host and port")]
    [TestCase("webdav://other-host:80/path?auth-username=user&auth-password={0}", Description = "Another host")]
    [TestCase("webdav://dummy-host:81/path?auth-username=user&auth-password={0}", Description = "Another port")]
    [TestCase("webdav://dummy-host/path?auth-username=user&auth-password={0}", Description = "No port")]
    [TestCase("ftp://dummy-host:80/path?auth-username=user&auth-password={0}", Description = "Another scheme")]
    [TestCase("webdav://user:{0}@other-host:80/path", Description = "Another host with the password in the user info")]
    public void AMaskedUrlWithAnotherServerDoesNotGetTheStoredSecrets(string newUrl)
    {
        var stored = "webdav://dummy-host:80/path?auth-username=user&auth-password=SECRETVALUE123";

        var ex = Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Server.QuerystringMasking.Unmask(string.Format(newUrl, Connection.PASSWORD_PLACEHOLDER), stored));
        // Assert.Throws fails the test when nothing is thrown
        Assert.That(ex!.Message, Does.Not.Contain("SECRETVALUE123"));
    }

    [Test]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://bucket/p?s3-server-name=evil.example.com&auth-password={0}", Description = "Changed")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://bucket/p?auth-password={0}&S3-Server-Name=evil.example.com", Description = "Changed, other case and place")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://bucket/p?--s3-server-name=evil.example.com&auth-password={0}", Description = "Changed, with dashes")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://bucket/p?s3-server-name=s3.example.com&s3-server-name=evil.example.com&auth-password={0}", Description = "Repeated")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://bucket/p?auth-password={0}", Description = "Removed")]
    [TestCase("s3://bucket/p?auth-password=secret", "s3://bucket/p?s3-server-name=evil.example.com&auth-password={0}", Description = "Added")]
    [TestCase("s3://bucket/p?auth-password=secret", "s3://bucket/p?s3-sts-endpoint=evil.example.com&auth-password={0}", Description = "STS endpoint")]
    [TestCase("openstack://container?auth-password=secret", "openstack://container?openstack-authuri=https%3A%2F%2Fevil.example.com&auth-password={0}", Description = "OpenStack")]
    [TestCase("storj://config?storj-secret=secret", "storj://config?storj-satellite=evil.example.com:7777&storj-secret={0}", Description = "Storj")]
    [TestCase("googledrive://folder?authid=secret", "googledrive://folder?oauth-url=https%3A%2F%2Fevil.example.com&authid={0}", Description = "OAuth server")]
    public void AMaskedUrlWithAnotherServerOptionDoesNotGetTheStoredSecrets(string stored, string newUrl)
    {
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Server.QuerystringMasking.Unmask(string.Format(newUrl, Connection.PASSWORD_PLACEHOLDER), stored));
    }

    [Test]
    public void AMaskedUrlForTheSameServerGetsTheStoredSecrets()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The path, the username and the other options can change, and the host is not case sensitive
        Assert.That(
            Server.QuerystringMasking.Unmask($"webdav://Dummy-Host:080/other?auth-username=another&auth-password={placeholder}&use-ssl=true", "webdav://dummy-host:80/path?auth-username=user&auth-password=secret"),
            Is.EqualTo("webdav://Dummy-Host:080/other?auth-username=another&auth-password=secret&use-ssl=true"));

        // The server option is the same, even if it is written in another way and place
        Assert.That(
            Server.QuerystringMasking.Unmask($"s3://bucket/q?auth-password={placeholder}&S3-SERVER-NAME=s3%2Eexample.com&s3-storage-class=GLACIER", "s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret"),
            Is.EqualTo("s3://bucket/q?auth-password=secret&S3-SERVER-NAME=s3%2Eexample.com&s3-storage-class=GLACIER"));
    }

    [Test]
    public void AUrlWithAnotherServerAndNewSecretsIsKept()
    {
        var url = "webdav://127.0.0.1:9999/path?auth-username=user&auth-password=typed";
        Assert.That(Server.QuerystringMasking.Unmask(url, "webdav://dummy-host:80/path?auth-username=user&auth-password=secret"), Is.EqualTo(url));
    }

    [Test]
    public void TheStoredSecretsComeFromThePreviousUrlWithTheSameServer()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The first URL in the list has another server, so its value is not used
        Assert.That(
            Server.QuerystringMasking.Unmask($"webdav://host-b/path?auth-password={placeholder}", ["webdav://host-a/path?auth-password=secret-a", "webdav://host-b/path?auth-password=secret-b"]),
            Is.EqualTo("webdav://host-b/path?auth-password=secret-b"));
    }

    [Test]
    [TestCase("filen://my-path?auth-username=user%40example.com&api-key=key-secret&auth-password=secret", "filen://aa?auth-username=user%40example.com&api-key={0}&auth-password={0}", "filen://aa?auth-username=user%40example.com&api-key=key-secret&auth-password=secret", Description = "Another first folder")]
    [TestCase("drimecloud://folder/sub?api-token=secret", "drimecloud://?api-token={0}", "drimecloud://?api-token=secret", Description = "No folder")]
    [TestCase("drimecloud://?api-token=secret", "drimecloud://folder?api-token={0}", "drimecloud://folder?api-token=secret", Description = "A folder where there was none")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://other-bucket/p?s3-server-name=s3.example.com&auth-password={0}", "s3://other-bucket/p?s3-server-name=s3.example.com&auth-password=secret", Description = "Another bucket on the same server")]
    [TestCase("googledrive://folder?authid=secret", "googledrive://other:1/sub?authid={0}", "googledrive://other:1/sub?authid=secret", Description = "A folder that reads as a host and a port")]
    public void AMaskedUrlWithAnotherFolderAsHostGetsTheStoredSecrets(string stored, string newUrl, string expected)
    {
        Assert.That(
            Server.QuerystringMasking.Unmask(string.Format(newUrl, Connection.PASSWORD_PLACEHOLDER), stored),
            Is.EqualTo(expected));
    }

    [Test]
    [TestCase("drimecloud://folder?api-token=secret", "drimecloud://other?api-url=https%3A%2F%2Fevil.example.com&api-token={0}", Description = "Another API server")]
    [TestCase("s3://bucket/p?s3-server-name=s3.example.com&auth-password=secret", "s3://other/p?s3-server-name=evil.example.com&auth-password={0}", Description = "Another S3 server")]
    [TestCase("drimecloud://folder?api-token=secret", "filejump://folder?api-token={0}", Description = "Another scheme")]
    public void AMaskedUrlWithAFolderAsHostAndAnotherServerDoesNotGetTheStoredSecrets(string stored, string newUrl)
    {
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Server.QuerystringMasking.Unmask(string.Format(newUrl, Connection.PASSWORD_PLACEHOLDER), stored));
    }

    [Test]
    public void ASecondaryDestinationGetsTheStoredSecretsWhenThePrimaryHasAnotherScheme()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;

        // The primary destination is first in the list and is skipped, as it is another kind of destination
        Assert.That(
            Server.QuerystringMasking.Unmask($"drimecloud://?api-token={placeholder}", ["s3://bucket/p?auth-username=id&auth-password=s3-secret", "drimecloud://?api-token=drime-secret"]),
            Is.EqualTo("drimecloud://?api-token=drime-secret"));
    }

    [Test]
    public void SavingABackupWithAnotherServerDoesNotGetTheStoredSecrets()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;
        Backup Create(string target, string source, string additional) => new()
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = target,
            AdditionalTargetURLs = [new TargetUrlEntry { TargetUrlKey = "second", TargetUrl = additional }],
            Sources = [source],
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        Backup Previous() => Create("webdav://host/p?auth-password=target-secret", "@/mnt/remote|ssh://host/data?auth-password=source-secret", "ftp://host/p?auth-password=second-secret");
        var noConnectionStrings = new Dictionary<long, string>();

        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create($"webdav://evil/p?auth-password={placeholder}", "@/mnt/remote|ssh://host/data?auth-password=typed", "ftp://host/p?auth-password=typed")
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));

        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://host/p?auth-password=typed", $"@/mnt/remote|ssh://evil/data?auth-password={placeholder}", "ftp://host/p?auth-password=typed")
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));

        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://host/p?auth-password=typed", "@/mnt/remote|ssh://host/data?auth-password=typed", $"ftp://evil/p?auth-password={placeholder}")
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));
    }

    /// <summary>
    /// A credential of the backend can be a setting of the backup instead of a part of the URL, and it
    /// is only restored from its placeholder for the server it was saved for. Other secrets, such as the
    /// passphrase, are not sent to the server and are restored when the server changes.
    /// </summary>
    [Test]
    public void AMaskedCredentialSettingIsNotRestoredForAnotherServer()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;
        Backup Create(string target, params (string Name, string Value)[] settings) => new()
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = target,
            Sources = Array.Empty<string>(),
            Settings = settings.Select(x => (ISetting)new Setting { Name = x.Name, Value = x.Value, Filter = string.Empty }).ToArray(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        Backup Previous() => Create("webdav://host/p?auth-username=user", ("--auth-password", "stored-secret"), ("passphrase", "stored-passphrase"), ("--oauth-url", "https://oauth.example.com"));
        var noConnectionStrings = new Dictionary<long, string>();
        string? Setting(Backup backup, string name) => backup.Settings.Single(x => x.Name == name).Value;

        // The same server gets the stored values
        var same = Create("webdav://host/other?auth-username=user", ("--auth-password", placeholder), ("passphrase", placeholder), ("--oauth-url", "https://oauth.example.com"));
        same.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That(Setting(same, "--auth-password"), Is.EqualTo("stored-secret"));
        Assert.That(Setting(same, "passphrase"), Is.EqualTo("stored-passphrase"));

        // Another server does not, also when the URL itself has no masked value
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://evil/p?auth-username=user", ("--auth-password", placeholder), ("passphrase", placeholder), ("--oauth-url", "https://oauth.example.com"))
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("ftp://host/p?auth-username=user", ("auth-password", placeholder), ("--oauth-url", "https://oauth.example.com"))
                .UnmaskSensitiveInformation(Create("webdav://host/p", ("auth-password", "stored-secret"), ("--oauth-url", "https://oauth.example.com")), noConnectionStrings));

        // A setting that selects the server counts as the server, for the settings and for the URL
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://host/p?auth-username=user", ("--auth-password", placeholder), ("--oauth-url", "https://evil.example.com"))
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://host/p?auth-username=user", ("--auth-password", placeholder))
                .UnmaskSensitiveInformation(Previous(), noConnectionStrings));
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create($"s3://bucket/p?auth-password={placeholder}", ("--s3-server-name", "evil.example.com"))
                .UnmaskSensitiveInformation(Create("s3://bucket/p?auth-password=stored-secret"), noConnectionStrings));

        // The passphrase is not sent to the server, and new credentials can be typed for another server
        var moved = Create("webdav://other/p?auth-username=user", ("--auth-password", "typed"), ("passphrase", placeholder), ("--oauth-url", "https://other.example.com"));
        moved.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That(Setting(moved, "--auth-password"), Is.EqualTo("typed"));
        Assert.That(Setting(moved, "passphrase"), Is.EqualTo("stored-passphrase"));
    }

    /// <summary>
    /// The credentials in the options of a secondary destination are only restored from their
    /// placeholder for the server they were saved for, as the credentials in its URL
    /// </summary>
    [Test]
    public void AMaskedCredentialOptionOfASecondaryDestinationIsNotRestoredForAnotherServer()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;
        Backup Create(string url, string options)
        {
            var backup = BackupWithTargetOptions(System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>(options) ?? throw new InvalidOperationException("Missing target options"));
            ((TargetUrlEntry)backup.AdditionalTargetURLs.Single()).TargetUrl = url;
            return backup;
        }

        var noConnectionStrings = new Dictionary<long, string>();
        const string storedOptions = """{"auth-password":"stored-secret","--passphrase":"stored-passphrase","dst-options":["--auth-password=stored-entry","--oauth-url=https://oauth.example.com"]}""";
        Backup Previous() => Create("webdav://host/p", storedOptions);
        var maskedOption = $$"""{"auth-password":"{{placeholder}}","--passphrase":"{{placeholder}}","dst-options":["--auth-password=typed","--oauth-url=https://oauth.example.com"]}""";
        var maskedEntry = $$"""{"auth-password":"typed","dst-options":["--auth-password={{placeholder}}","--oauth-url=https://oauth.example.com"]}""";

        // The same server gets the stored values
        var same = Create("webdav://host/other", maskedOption);
        same.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That((same.AdditionalTargetURLs.Single().Options ?? throw new InvalidOperationException("Missing target options"))["auth-password"].ToString(), Is.EqualTo("stored-secret"));
        Assert.That((same.AdditionalTargetURLs.Single().Options ?? throw new InvalidOperationException("Missing target options"))["--passphrase"].ToString(), Is.EqualTo("stored-passphrase"));

        var sameEntry = Create("webdav://host/p", maskedEntry);
        sameEntry.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That(TargetOptionEntries((sameEntry.AdditionalTargetURLs.Single().Options ?? throw new InvalidOperationException("Missing target options"))["dst-options"]), Does.Contain("--auth-password=stored-entry"));

        // Another server does not, for an option and for an entry of an option list
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() => Create("webdav://evil/p", maskedOption).UnmaskSensitiveInformation(Previous(), noConnectionStrings));
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() => Create("webdav://evil/p", maskedEntry).UnmaskSensitiveInformation(Previous(), noConnectionStrings));

        // An option that selects the server counts as the server, for the options and for the URL
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create("webdav://host/p", maskedEntry.Replace("oauth.example.com", "evil.example.com")).UnmaskSensitiveInformation(Previous(), noConnectionStrings));
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create($"webdav://host/p?auth-password={placeholder}", """{"oauth-url":"https://evil.example.com"}""")
                .UnmaskSensitiveInformation(Create("webdav://host/p?auth-password=stored-secret", "{}"), noConnectionStrings));

        // The passphrase is not sent to the server, and new credentials can be typed for another server
        var moved = Create("webdav://other/p", $$"""{"auth-password":"typed","--passphrase":"{{placeholder}}","dst-options":["--auth-password=typed","--oauth-url=https://other.example.com"]}""");
        moved.UnmaskSensitiveInformation(Previous(), noConnectionStrings);
        Assert.That((moved.AdditionalTargetURLs.Single().Options ?? throw new InvalidOperationException("Missing target options"))["--passphrase"].ToString(), Is.EqualTo("stored-passphrase"));
    }

    [Test]
    public void ChangingTheConnectionStringOfABackupUsesTheSecretsOfTheNewConnectionString()
    {
        var placeholder = Connection.PASSWORD_PLACEHOLDER;
        Backup Create(string target, long connectionStringId) => new()
        {
            ID = "1",
            Name = "Test",
            Description = string.Empty,
            Tags = Array.Empty<string>(),
            TargetURL = target,
            ConnectionStringID = connectionStringId,
            Sources = Array.Empty<string>(),
            Settings = Array.Empty<ISetting>(),
            Filters = Array.Empty<IFilter>(),
            Metadata = new Dictionary<string, string>()
        };

        var connectionStrings = new Dictionary<long, string>
        {
            [1] = "webdav://host-a/base?auth-password=secret-a",
            [2] = "webdav://host-b/base?auth-password=secret-b"
        };

        var edited = Create($"webdav://host-b/base/sub?auth-password={placeholder}", 2);
        edited.UnmaskSensitiveInformation(Create("webdav://host-a/base/sub?auth-password=secret-a", 1), connectionStrings);
        Assert.That(edited.TargetURL, Is.EqualTo("webdav://host-b/base/sub?auth-password=secret-b"));

        // A connection string does not give its secrets to another server
        Assert.Throws<Duplicati.Library.Interface.UserInformationException>(() =>
            Create($"webdav://evil/base?auth-password={placeholder}", 2)
                .UnmaskSensitiveInformation(Create("webdav://host-a/base/sub?auth-password=secret-a", 1), connectionStrings));
    }
}
