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

using Duplicati.Library.Interface;
using Duplicati.Library.SourceProvider.Builtin.PostgreSQL;
using Duplicati.Library.Utility;

namespace Duplicati.Library.SourceProvider.Builtin.MySQL;

/// <summary>
/// The ids of the messages and errors the provider reports
/// </summary>
internal static class MySQLEventIds
{
    public const string ToolFailed = "MySQLToolFailed";
    public const string ToolNotFound = "MySQLToolNotFound";
    public const string ToolNotStarted = "MySQLToolNotStarted";
    public const string UnexpectedAnswer = "MySQLUnexpectedAnswer";
    public const string UnsupportedServerVersion = "MySQLUnsupportedServerVersion";
    public const string InvalidOption = "MySQLInvalidOption";
    public const string MissingOption = "MySQLMissingOption";
    public const string DatabaseTooLarge = "MySQLDatabaseTooLarge";
    public const string OtherDumpProgram = "MySQLOtherDumpProgram";
    public const string NotEncrypted = "MySQLNotEncrypted";

    public const string RestoreMixedVersions = "MySQLRestoreMixedVersions";
    public const string RestoreNoDefinitions = "MySQLRestoreNoDefinitions";
    public const string RestoreTableNotInBackup = "MySQLRestoreTableNotInBackup";
    public const string RestoreTableHasRows = "MySQLRestoreTableHasRows";
    public const string RestoreUnknownEntry = "MySQLRestoreUnknownEntry";
    public const string RestoreTargetNotEmpty = "MySQLRestoreTargetNotEmpty";
    public const string RestorePartialDatabase = "MySQLRestorePartialDatabase";
    public const string RestoreLegacyNotSupported = "MySQLRestoreLegacyNotSupported";
    public const string RestoreFailed = "MySQLRestoreFailed";
    public const string RestoreSelectionIncomplete = "MySQLRestoreSelectionIncomplete";
}

/// <summary>
/// The options of the MySQL source provider, read from the source URL and the backup options.
/// A certificate given as text is kept in a temporary file while the options are in use, as the
/// client programs read it from a file; disposing the options removes it.
/// </summary>
public sealed class MySQLOptions : IDisposable
{
    /// <summary>The URL scheme that selects the provider, for MySQL and for MariaDB</summary>
    public const string Scheme = "mysql";

    /// <summary>The option with the server host name</summary>
    public const string HostOption = "mysql-host";
    /// <summary>The option with the server port</summary>
    public const string PortOption = "mysql-port";
    /// <summary>The option with the name of the database to back up</summary>
    public const string DatabaseOption = "mysql-database";
    /// <summary>The option with the user to connect as</summary>
    public const string UsernameOption = "mysql-username";
    /// <summary>The option with the password of the user</summary>
    public const string PasswordOption = "mysql-password";
    /// <summary>The option with the TLS mode of the connection</summary>
    public const string SslModeOption = "mysql-sslmode";
    /// <summary>The option with the file that holds the certificate the server is verified against</summary>
    public const string SslCaOption = "mysql-sslca";
    /// <summary>The option with the certificate itself, as PEM text, for where there is no file to point to</summary>
    public const string SslCaContentOption = "mysql-sslca-content";
    /// <summary>The option with the largest database a backup may cover</summary>
    public const string MaxDatabaseSizeOption = "mysql-max-database-size";
    /// <summary>The option with the folder that holds the client programs</summary>
    public const string ClientPathOption = "mysql-client-path";

    /// <summary>What a certificate in PEM text starts with</summary>
    private const string PemCertificateHeader = "-----BEGIN CERTIFICATE-----";

    /// <summary>The port used when none is given</summary>
    public const int DefaultPort = 3306;

    /// <summary>Connect without TLS</summary>
    public const string SslModeDisabled = "disabled";
    /// <summary>Connect with TLS, without checking who the server is</summary>
    public const string SslModeRequired = "required";
    /// <summary>Connect with TLS and check the certificate of the server</summary>
    public const string SslModeVerifyCa = "verify-ca";
    /// <summary>Connect with TLS and check the certificate of the server and the name in it</summary>
    public const string SslModeVerifyIdentity = "verify-identity";
    /// <summary>The TLS modes. A mode that falls back to a connection without TLS is not offered.</summary>
    public static readonly string[] SslModes = [SslModeDisabled, SslModeRequired, SslModeVerifyCa, SslModeVerifyIdentity];

    /// <summary>The server host name</summary>
    public required string Host { get; init; }
    /// <summary>The server port</summary>
    public required int Port { get; init; }
    /// <summary>The database to back up</summary>
    public required string Database { get; init; }
    /// <summary>The user to connect as</summary>
    public required string Username { get; init; }
    /// <summary>The password of the user, or null to connect without one</summary>
    public required string? Password { get; init; }
    /// <summary>The TLS mode</summary>
    public required string SslMode { get; init; }
    /// <summary>The file with the certificate the server is verified against, or null</summary>
    public required string? SslCa { get; init; }
    /// <summary>True when the source is listed to be shown, and no dump is started</summary>
    public required bool EnumerationMode { get; init; }
    /// <summary>The filter of the backup, or null when it has none</summary>
    public required IFilter? Filter { get; init; }
    /// <summary>The largest database a backup may cover, in bytes, or null when there is no limit</summary>
    public required long? MaxDatabaseSize { get; init; }
    /// <summary>The folder with the client programs, or null to look in the standard places</summary>
    public required string? ClientPath { get; init; }
    /// <summary>The block size of the backup, in bytes</summary>
    public required int BlockSize { get; init; }

    /// <summary>The temporary file with a certificate that was given as text, or null</summary>
    private TempFile? m_sslCaFile;

    /// <summary>The command line arguments the provider supports</summary>
    public static IList<ICommandLineArgument> SupportedCommands =>
    [
        new CommandLineArgument(HostOption, CommandLineArgument.ArgumentType.String, Strings.MySQLSourceProvider.HostShort, Strings.MySQLSourceProvider.HostLong),
        new CommandLineArgument(PortOption, CommandLineArgument.ArgumentType.Integer, Strings.MySQLSourceProvider.PortShort, Strings.MySQLSourceProvider.PortLong, DefaultPort.ToString()),
        new CommandLineArgument(DatabaseOption, CommandLineArgument.ArgumentType.String, Strings.MySQLSourceProvider.DatabaseShort, Strings.MySQLSourceProvider.DatabaseLong),
        new CommandLineArgument(UsernameOption, CommandLineArgument.ArgumentType.String, Strings.MySQLSourceProvider.UsernameShort, Strings.MySQLSourceProvider.UsernameLong),
        new CommandLineArgument(PasswordOption, CommandLineArgument.ArgumentType.Password, Strings.MySQLSourceProvider.PasswordShort, Strings.MySQLSourceProvider.PasswordLong),
        new CommandLineArgument(SslModeOption, CommandLineArgument.ArgumentType.Enumeration, Strings.MySQLSourceProvider.SslModeShort, Strings.MySQLSourceProvider.SslModeLong, SslModeRequired, [], SslModes),
        new CommandLineArgument(SslCaOption, CommandLineArgument.ArgumentType.Path, Strings.MySQLSourceProvider.SslCaShort, Strings.MySQLSourceProvider.SslCaLong),
        new CommandLineArgument(SslCaContentOption, CommandLineArgument.ArgumentType.String, Strings.MySQLSourceProvider.SslCaContentShort, Strings.MySQLSourceProvider.SslCaContentLong),
        new CommandLineArgument(MaxDatabaseSizeOption, CommandLineArgument.ArgumentType.Size, Strings.MySQLSourceProvider.MaxDatabaseSizeShort, Strings.MySQLSourceProvider.MaxDatabaseSizeLong),
        new CommandLineArgument(ClientPathOption, CommandLineArgument.ArgumentType.Path, Strings.MySQLSourceProvider.ClientPathShort, Strings.MySQLSourceProvider.ClientPathLong),
    ];

    /// <summary>
    /// Reads the options. The loader of the provider has already added the options in the URL,
    /// where a value in the URL wins over the same option given to the operation.
    /// </summary>
    /// <param name="options">The options, with those of the URL</param>
    /// <returns>The parsed options</returns>
    public static MySQLOptions Parse(IReadOnlyDictionary<string, string?> options)
    {
        string? Get(string name)
            => options.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

        string Required(string name)
            => Get(name) ?? throw new UserInformationException(Strings.MySQLSourceProvider.MissingOption(name), MySQLEventIds.MissingOption);

        static UserInformationException Invalid(string name, string value, Exception? inner = null)
            => new(Strings.MySQLSourceProvider.InvalidOption(name, value), MySQLEventIds.InvalidOption, inner);

        var port = DefaultPort;
        if (Get(PortOption) is { } portText && (!int.TryParse(portText, out port) || port <= 0 || port > 65535))
            throw Invalid(PortOption, portText);

        var sslMode = Get(SslModeOption) ?? SslModeRequired;
        if (!SslModes.Contains(sslMode, StringComparer.Ordinal))
            throw Invalid(SslModeOption, sslMode);

        // The rows are padded to the block size, so this must be the value the backup itself uses
        var blockSize = Sizeparser.ParseSize(Get(PostgreSQLOptions.BlockSizeOption) ?? PostgreSQLOptions.DefaultBlockSize, "kb");
        if (blockSize <= 0 || blockSize > int.MaxValue)
            throw Invalid(PostgreSQLOptions.BlockSizeOption, blockSize.ToString());

        long? maxDatabaseSize = null;
        if (Get(MaxDatabaseSizeOption) is { } maxDatabaseSizeText)
        {
            try
            {
                maxDatabaseSize = Sizeparser.ParseSize(maxDatabaseSizeText, "mb");
            }
            catch (Exception ex)
            {
                throw Invalid(MaxDatabaseSizeOption, maxDatabaseSizeText, ex);
            }

            if (maxDatabaseSize <= 0)
                throw Invalid(MaxDatabaseSizeOption, maxDatabaseSizeText);
        }

        var sslCa = Get(SslCaOption);
        var sslCaContent = Get(SslCaContentOption);
        if (sslCa != null && sslCaContent != null)
            throw new UserInformationException(Strings.MySQLSourceProvider.CertificateGivenTwice(SslCaOption, SslCaContentOption), MySQLEventIds.InvalidOption);
        if (sslCaContent != null && !sslCaContent.Contains(PemCertificateHeader, StringComparison.Ordinal))
            throw new UserInformationException(Strings.MySQLSourceProvider.CertificateNotPem(SslCaContentOption), MySQLEventIds.InvalidOption);

        // The rest is read first, so no file is left behind when an option is refused
        var host = Required(HostOption);
        var database = Required(DatabaseOption);
        var username = Required(UsernameOption);

        TempFile? sslCaFile = null;
        if (sslCaContent != null)
        {
            sslCaFile = new TempFile();
            try
            {
                File.WriteAllText(sslCaFile, sslCaContent.Trim() + "\n");
            }
            catch
            {
                sslCaFile.Dispose();
                throw;
            }
        }

        return new MySQLOptions
        {
            Host = host,
            Port = port,
            Database = database,
            Username = username,
            Password = Get(PasswordOption),
            SslMode = sslMode,
            SslCa = sslCaFile != null ? (string)sslCaFile : sslCa,
            MaxDatabaseSize = maxDatabaseSize,
            EnumerationMode = Library.Utility.Utility.ParseBool(Get(PostgreSQLOptions.EnumerationModeOption), false),
            Filter = PostgreSQLOptions.ParseFilter(Get(PostgreSQLOptions.FilterOption)),
            ClientPath = Get(ClientPathOption),
            BlockSize = (int)blockSize,
            m_sslCaFile = sslCaFile,
        };
    }

    /// <summary>
    /// Removes the temporary file of a certificate that was given as text
    /// </summary>
    public void Dispose()
    {
        m_sslCaFile?.Dispose();
        m_sslCaFile = null;
    }
}
