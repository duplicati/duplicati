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

using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Duplicati.Library.Encryption;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.RemoteControl;

namespace Duplicati.Agent;

/// <summary>
/// Settings for the agent
/// </summary>
/// <param name="Filename">The filename of the settings</param>
/// <param name="JWT">The JWT used for authentication</param>
/// <param name="ServerUrl">The URL of the server</param>
/// <param name="SettingsEncryptionKey">The encryption key for the local settings</param>
/// <param name="ServerCertificates">The server certificates</param>
/// <param name="Key">The encryption key to use for agent settings</param>
/// <param name="PendingSettings">Serialized registration settings awaiting application</param>
public sealed record Settings(
    string Filename,
    string JWT,
    string ServerUrl,
    string CertificateUrl,
    string? SettingsEncryptionKey,
    IEnumerable<MiniServerCertificate> ServerCertificates,
    EncryptedFieldHelper.KeyInstance? Key,
    string? PendingSettings
)
{
    /// <summary>
    /// Gets the default settings file path
    /// </summary>
    public static readonly string DefaultSettingsFile = GetSettingsPath();
    /// <summary>
    /// Gets the default settings file name
    /// </summary>
    public const string DefaultSettingsFilename = "agent.json";

    /// <summary>
    /// The encryption key to use for agent settings
    /// </summary>
    private static readonly EncryptedFieldHelper.KeyInstance? DefaultKey = null;

    /// <summary>
    /// Shared JSON serialization options
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Loads the settings from a file
    /// </summary>
    /// <param name="path">The path to the file</param>
    /// <returns>The loaded settings</returns>
    public static Settings Load(string path, string? key)
    {
        var keyInstance = string.IsNullOrWhiteSpace(key)
            ? DefaultKey
            : EncryptedFieldHelper.KeyInstance.CreateKey(key);

        var tmp = (File.Exists(path) ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), JsonOptions) : null)
            ?? new Settings(path, string.Empty, string.Empty, string.Empty, string.Empty, Array.Empty<MiniServerCertificate>(), null, null);

        try
        {
            return tmp with
            {
                Filename = path,
                JWT = EncryptedFieldHelper.Decrypt(tmp.JWT, keyInstance),
                SettingsEncryptionKey = EncryptedFieldHelper.Decrypt(tmp.SettingsEncryptionKey, keyInstance),
                PendingSettings = EncryptedFieldHelper.Decrypt(tmp.PendingSettings, keyInstance),
                Key = keyInstance
            };
        }
        catch (SettingsEncryptionKeyMismatchException sek)
        {
            throw new UserInformationException("Invalid settings key provided", "InvalidAgentSettingsKey", sek);
        }
        catch (SettingsEncryptionKeyMissingException sek)
        {
            throw new UserInformationException("Settings file is encrypted but key is missing", "AgentSettingsKeyMissing", sek);
        }
    }

    /// <summary>
    /// The name of the secret that holds the key for the settings file, when no passphrase is given
    /// </summary>
    public const string DefaultKeySecretName = "duplicati-agent-settings-key";

    /// <summary>
    /// Checks if the settings file has encrypted fields
    /// </summary>
    /// <param name="path">The path to the file</param>
    /// <returns><c>true</c> if the file exists and has encrypted fields</returns>
    public static bool IsEncrypted(string path)
    {
        if (!File.Exists(path))
            return false;

        var tmp = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), JsonOptions);
        return tmp != null && (EncryptedFieldHelper.IsEncryptedString(tmp.JWT) || EncryptedFieldHelper.IsEncryptedString(tmp.SettingsEncryptionKey) || EncryptedFieldHelper.IsEncryptedString(tmp.PendingSettings));
    }

    /// <summary>
    /// Gets the key for the settings file from the secret provider, to use when no passphrase is given.
    /// The key is created and stored in the provider if there is none, unless the file is already encrypted,
    /// as a new key cannot read it.
    /// </summary>
    /// <param name="provider">The default secret provider, if any</param>
    /// <param name="path">The path to the settings file</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The key, or <c>null</c> if the provider has no key and none could be stored</returns>
    public static async Task<string?> GetOrCreateDefaultKeyAsync(ISecretProvider? provider, string path, CancellationToken cancellationToken)
    {
        if (provider == null)
            return null;

        try
        {
            var existing = await provider.ResolveSecretAsync(DefaultKeySecretName, cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(existing))
                return existing;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A provider reports a secret it does not have as an error
        }

        if (!provider.IsSetSupported || IsEncrypted(path))
            return null;

        var created = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        try
        {
            await provider.SetSecretAsync(DefaultKeySecretName, created, false, cancellationToken).ConfigureAwait(false);

            // The file is only encrypted with a key that can be read back
            var stored = await provider.ResolveSecretAsync(DefaultKeySecretName, cancellationToken).ConfigureAwait(false);
            return stored == created ? created : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// Saves the settings 
    /// </summary>
    public void Save()
    {
        var tmp = this with { Key = null, Filename = null! };
        tmp = Key == null || Key.IsBlacklisted
            ? tmp
            : tmp with
            {
                JWT = EncryptFieldIfPossible(JWT, Key),
                SettingsEncryptionKey = EncryptFieldIfPossible(SettingsEncryptionKey, Key),
                PendingSettings = EncryptFieldIfPossible(PendingSettings, Key)
            };

        File.WriteAllText(Filename, JsonSerializer.Serialize(tmp, JsonOptions));
    }

    /// <summary>
    /// Deserializes any pending registration settings that have not yet been applied to the local server.
    /// </summary>
    internal Dictionary<string, string?>? GetPendingSettings()
    {
        if (string.IsNullOrWhiteSpace(PendingSettings))
            return null;

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string?>>(PendingSettings, JsonOptions);
            return parsed != null && parsed.Count > 0 ? parsed : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Returns a copy of these settings with serialized pending registration settings (or null to clear them).
    /// </summary>
    internal Settings WithPendingSettings(Dictionary<string, string?>? pendingSettings)
        => this with
        {
            PendingSettings = pendingSettings != null && pendingSettings.Count > 0
                ? JsonSerializer.Serialize(pendingSettings, JsonOptions)
                : null
        };

    /// <summary>
    /// Encrypts a field if possible
    /// </summary>
    /// <param name="value">The value to encrypt</param>
    /// <returns>The encrypted value</returns>
    [return: NotNullIfNotNull("value")]
    private static string? EncryptFieldIfPossible(string? value, EncryptedFieldHelper.KeyInstance? key)
    {
        if (key == null || key.IsBlacklisted)
            return value;
        if (value == null)
            return null;
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        return EncryptedFieldHelper.Encrypt(value, key);
    }

    /// <summary>
    /// Gets the default settings file path
    /// </summary>
    /// <returns>The path to the settings file</returns>
    private static string GetSettingsPath()
    {
        // Ideally, this should use DataFolderManager.DATAFOLDER, but we cannot due to backwards compatibility
        var folder = Library.AutoUpdater.DataFolderLocator.GetDefaultStorageFolder(DefaultSettingsFilename, true);
        return Path.Combine(folder, DefaultSettingsFilename);
    }
}
