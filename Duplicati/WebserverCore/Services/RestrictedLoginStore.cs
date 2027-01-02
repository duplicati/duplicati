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

using System.Text.Json;
using System.Text.Json.Serialization;
using Duplicati.Server;
using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.WebserverCore.Services;

/// <summary>
/// Keeps the restricted login in the server settings, with the hash of its password
/// </summary>
/// <param name="connection">The server database connection</param>
public class RestrictedLoginStore(Connection connection) : IRestrictedLoginStore
{
    /// <summary>
    /// The options used to store the login
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// The login as it is stored
    /// </summary>
    /// <param name="Password">The hash of the password</param>
    /// <param name="Entry">The rules of the login</param>
    private sealed record StoredLogin(PbkdfConfig Password, RestrictedLoginEntry Entry);

    /// <inheritdoc/>
    public RestrictedLoginEntry? Get()
        => Parse(connection.ApplicationSettings.RestrictedLogin)?.Entry;

    /// <inheritdoc/>
    public bool VerifyPassword(string password)
        => VerifyPassword(connection.ApplicationSettings, password);

    /// <summary>
    /// Checks a password against the one of the restricted login
    /// </summary>
    /// <param name="settings">The server settings</param>
    /// <param name="password">The password to check</param>
    /// <returns><c>true</c> if there is a restricted login, and it has this password</returns>
    public static bool VerifyPassword(Duplicati.Server.Database.ServerSettings settings, string password)
        => !string.IsNullOrWhiteSpace(password)
            && Parse(settings.RestrictedLogin)?.Password.VerifyPassword(password) == true;

    /// <inheritdoc/>
    public bool Set(string? password, RestrictedLoginEntry entry)
    {
        // The hash is slow to calculate, so it is made before the settings are locked
        var newPassword = string.IsNullOrWhiteSpace(password) ? null : PbkdfConfig.CreatePBKDF2(password);
        var stored = false;
        connection.ApplicationSettings.UpdateRestrictedLogin(json =>
        {
            var hash = newPassword ?? Parse(json)?.Password;
            if (hash == null)
                return json;

            stored = true;
            return JsonSerializer.Serialize(new StoredLogin(hash, entry), JsonOptions);
        });

        return stored;
    }

    /// <inheritdoc/>
    public bool Remove()
    {
        var removed = false;
        connection.ApplicationSettings.UpdateRestrictedLogin(json =>
        {
            removed = !string.IsNullOrWhiteSpace(json);
            return null;
        });

        return removed;
    }

    /// <summary>
    /// Reads the stored login
    /// </summary>
    /// <param name="json">The login as stored in the settings</param>
    /// <returns>The login, or <c>null</c> if there is none</returns>
    private static StoredLogin? Parse(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<StoredLogin>(json, JsonOptions);
}
