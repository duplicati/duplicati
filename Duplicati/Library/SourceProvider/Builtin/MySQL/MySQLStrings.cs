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

using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.SourceProvider.Strings;

internal static class MySQLSourceProvider
{
    public static string DisplayName => LC.L(@"MySQL or MariaDB database");
    public static string Description => LC.L(@"Backs up a MySQL or MariaDB database with mysqldump or mariadb-dump. The dump is read as a stream and stored as one entry per table, so a single table can be restored. Supports MySQL 8.0 and MariaDB 10.6, and newer.");
    public static string HostShort => LC.L(@"The database server");
    public static string HostLong => LC.L(@"The host name or address of the MySQL or MariaDB server. The connection is always made over TCP.");
    public static string PortShort => LC.L(@"The server port");
    public static string PortLong => LC.L(@"The port the MySQL or MariaDB server listens on.");
    public static string DatabaseShort => LC.L(@"The database to back up");
    public static string DatabaseLong => LC.L(@"The name of the database to back up. A backup source covers exactly one database.");
    public static string UsernameShort => LC.L(@"The user to connect as");
    public static string UsernameLong => LC.L(@"The user that reads the database. It needs the privileges SELECT, SHOW VIEW, TRIGGER and EVENT on the database, and must be able to see the functions and procedures, which takes SHOW_ROUTINE on MySQL, SHOW CREATE ROUTINE on MariaDB 11.3 and newer, and SELECT on mysql.proc on older MariaDB versions.");
    public static string PasswordShort => LC.L(@"The password of the user");
    public static string PasswordLong => LC.L(@"The password of the user. It is given to the client programs through their environment and never on a command line.");
    public static string SslModeShort => LC.L(@"The TLS mode of the connection");
    public static string SslModeLong => LC.L(@"How the connection is encrypted and the server verified. Use ""disabled"" for a server without TLS, ""required"" to encrypt the connection without verifying the server, ""verify-ca"" to also verify the certificate of the server, and ""verify-identity"" to also verify the host name in it. The client programs of MariaDB verify the host name with both of the last two.");
    public static string SslCaShort => LC.L(@"The certificate authority file");
    public static string SslCaLong => LC.L(@"The path to a file with the certificate that the server certificate is verified against, for the verify-ca and verify-identity modes.");
    public static string SslCaContentShort => LC.L(@"The certificate authority");
    public static string SslCaContentLong => LC.L(@"The certificate that the server certificate is verified against, as PEM text, for the verify-ca and verify-identity modes. Use this where there is no file to point to.");
    public static string MaxDatabaseSizeShort => LC.L(@"The largest database to back up");
    public static string MaxDatabaseSizeLong => LC.L(@"The largest size the tables and indexes of the database may have, as the server reports it. A backup of a larger database fails before anything is read. Without this there is no limit.");
    public static string ClientPathShort => LC.L(@"The folder with the client programs");
    public static string ClientPathLong => LC.L(@"The folder that holds the client programs, mysql and mysqldump or mariadb and mariadb-dump. If not set, the search path is used, and then the folders the installers use on Windows and macOS.");

    public static string CertificateGivenTwice(string fileOption, string contentOption) => LC.L(@"Set the certificate authority with --{0} or with --{1}, not with both", fileOption, contentOption);
    public static string CertificateNotPem(string option) => LC.L(@"The value of --{0} is not a certificate in PEM format", option);
    public static string MissingOption(string name) => LC.L(@"The option --{0} is required for a MySQL or MariaDB database", name);
    public static string InvalidOption(string name, string value) => LC.L(@"The value ""{1}"" is not valid for the option --{0}", name, value);
    public static string DatabaseTooLarge(string database, string size, string limit, string option) => LC.L(@"The database {0} is {1}, which is more than the {2} a backup of it may cover (--{3})", database, size, limit, option);
    public static string UnsupportedServerVersion(string version, string mysql, string mariadb) => LC.L(@"The server runs version {0}. MySQL {1} and MariaDB {2}, and newer, are supported.", version, mysql, mariadb);
    public static string NotEncrypted(string option, string value) => LC.L(@"The connection to the server is not encrypted. Set up TLS on the server, or set --{0}={1} if the network is trusted.", option, value);
    public static string ToolNotFound(string names, string option) => LC.L(@"None of these programs was found: {0}. Install the client programs of MySQL or MariaDB, or set --{1} to the folder they are in.", names, option);
    public static string ToolNotStarted(string tool, string message) => LC.L(@"Failed to start {0}: {1}", tool, message);
    public static string ToolFailed(string tool, int exitCode, string message) => LC.L(@"{0} failed with exit code {1}: {2}", tool, exitCode, message);
    public static string UnexpectedAnswer => LC.L(@"The server answered with something other than what was asked for");
    public static string UnexpectedDump(string what) => LC.L(@"The dump of the database has something that is not expected: {0}", what);
    public static string GeneratedColumns(string tables, string option) => LC.L(@"The server is MySQL, and these tables have generated columns, which the dump program of MariaDB writes in a way that MySQL cannot restore: {0}. Install the client programs of MySQL, and set --{1} to their folder if those of MariaDB are found first.", tables, option);
    public static string TableChanged(string table, string column) => LC.L(@"The table {0} was changed while the database was dumped: its rows have the column {1}, which the table did not have when the dump started", table, column);
    public static string WriteTimeoutHint(long seconds) => LC.L(@"The server ends a connection that it cannot write to for {0} seconds (net_write_timeout), and the dump program of MariaDB does not raise that for its session. A backup that waits longer for an upload, or reads other sources first, loses the dump. Raise net_write_timeout on the server.", seconds);
    public static string DumpEndedEarly(string message) => LC.L(@"The dump ended before it was complete: {0}", message);
    public static string TableOpenedTwice(string path) => LC.L(@"The entry {0} can only be read once", path);
    public static string ListedEntryNotReadable(string path) => LC.L(@"The entry {0} was listed to be shown and has no dump to be read from", path);
}

internal static class MySQLRestoreProvider
{
    public static string Description => LC.L(@"Restores a backup of a MySQL or MariaDB database into a database. The rows are loaded as they are restored, so nothing the size of the database is written to disk. Supports MySQL 8.0 and MariaDB 10.6, and newer.");
    public static string ModeShort => LC.L(@"What the restore does to the database");
    public static string ModeLong => LC.L(@"Use ""database"" to restore the whole database: its tables are created, the rows are loaded, and then the triggers, events, functions, procedures and views are created. This needs every table of the backup to be part of the restore, and with --overwrite the tables of the backup that exist are dropped first. Use ""tables"" to load only the rows of the restored tables into tables that exist. The foreign keys are not checked for the loaded rows, and with --overwrite the rows that exist are replaced.");
    public static string CreateTablesShort => LC.L(@"Create missing tables");
    public static string CreateTablesLong => LC.L(@"When only tables are restored, create a restored table that does not exist in the database before its rows are loaded.");
    public static string AllowMixedVersionsShort => LC.L(@"Restore a database with tables from different dumps");
    public static string AllowMixedVersionsLong => LC.L(@"A backup version where the dump failed part-way holds some tables from an earlier dump, and they may not fit the rest of the database. A restore of the whole database from such a version, or one where it cannot be told which dump the entries come from (as with --skip-metadata), is refused unless this option is set.");
    public static string AllowMissingTablesShort => LC.L(@"Restore a database where tables are missing");
    public static string AllowMissingTablesLong => LC.L(@"A restore of the whole database needs every entry of the backup. A table can be missing because a filter left it out of the backup or the restore. Set this option to restore the rest anyway, with the missing tables left empty.");
    public static string SkipDefinersShort => LC.L(@"Create programs and views with the restoring user");
    public static string SkipDefinersLong => LC.L(@"A trigger, event, function, procedure or view is created with the user it had, and by default runs with the privileges of that user. Creating it for another user takes a privilege on the server. Set this option to create them all with the user that restores. They then run with the privileges of that user, which can be more than they had.");
    public static string LegacyRestoreNotSupported(string option) => LC.L(@"A restore to a MySQL or MariaDB database cannot use --{0}, as the database entries can only be written from their start to their end", option);

    public static string TargetNotEmpty(string database, long tables) => LC.L(@"The database {0} already has {1} tables and views. A restore of the whole database needs an empty database, unless the restore is allowed to replace what exists (--overwrite).", database, tables);
    public static string DefinitionsMissing => LC.L(@"The restore does not include the statements that create the tables (the entry ""definitions""). Restore the whole database, or use --mysql-restore-mode=tables to load only the rows of the selected tables.");
    public static string DefinitionsNeeded(string table) => LC.L(@"The table {0} cannot be created without the statements that create the tables (the entry ""definitions""). Include it in the restore.", table);
    public static string EntryRunIdsUnknown(string option) => LC.L(@"It cannot be told which dump the restored entries come from, as their metadata was not restored (as with --skip-metadata), so the restore to the database was stopped. Restore with the metadata, or set --{0} to restore this version anyway.", option);
    public static string NotADatabaseEntry(string path) => LC.L(@"The entry {0} is not part of a MySQL or MariaDB backup and cannot be restored to a database", path);
    public static string TableNotInBackup(string table) => LC.L(@"This version of the backup has no statement that creates the table {0}", table);
    public static string TableHasRows(string table) => LC.L(@"The table {0} already has rows. Allow the restore to replace what exists (--overwrite) to replace them.", table);
    public static string TableIncomplete(string table) => LC.L(@"The rows of {0} ended before their end marker, so nothing was loaded", table);
    public static string UnexpectedRows(string table) => LC.L(@"The rows of {0} are damaged: there is something else where their end marker is expected", table);
    public static string ReadNotSupported(string path) => LC.L(@"The entry {0} cannot be read back from the database", path);
    public static string SelectionIncomplete(string missing, string option) => LC.L(@"A restore of the whole database needs every entry of the backup, and these are not part of the restore: {0}. Nothing was changed in the database. Restore the whole database, use --mysql-restore-mode=tables, or set --{1} to restore without them.", missing, option);
    public static string PartialDatabase(int restored, int total, string missing, string option) => LC.L(@"The restore loaded {0} of the {1} entries of the database, so the triggers, events, functions, procedures and views were not created. Not restored: {2}. Restore the whole database, use --mysql-restore-mode=tables, or set --{3} if the missing entries were left out of the backup on purpose.", restored, total, missing, option);
    public static string PartialDatabaseWarning(string missing) => LC.L(@"The database is restored without these entries of the backup: {0}", missing);
    public static string MixedVersions(string entries, string option) => LC.L(@"This version of the backup holds entries from another dump than the rest, so the database may not be consistent: {0}. The rows are loaded, but the triggers, events, functions, procedures and views were not created. Restore another version, or set --{1} to restore this one.", entries, option);
    public static string DefinersNotAllowed(string message, string option) => LC.L(@"The tables and their rows are restored, but the user may not create the triggers, events, functions, procedures or views for the users they had. Restore with a user that may, or set --{1} to create them with the user that restores. {0}", message, option);
    public static string ProgramsNotCreated(string message) => LC.L(@"The tables and their rows are restored, but not all of the triggers, events, functions, procedures and views could be created. {0}", message);
    public static string StepsFailed(string messages) => LC.L(@"The restore to the database failed: {0}", messages);
}

internal static class MySQLWebModule
{
    public static string DisplayName => LC.L(@"MySQL and MariaDB database checks");
    public static string Description => LC.L(@"Checks a MySQL or MariaDB database before it is backed up or restored to: whether the user can do what is needed, and how much the database holds.");
    public static string OperationLong => LC.L(@"Use ""CheckPermissions"" to check what the user can do, and ""CountItems"" to count the tables and read the size of the database.");

    public static string ServerVersion(string version) => LC.L(@"The version of the server is {0}.", version);
    public static string DumpProgram(string version) => LC.L(@"The dump is made with {0}.", version);
    public static string OtherDumpProgram(string version) => LC.L(@"The dump is made with {0}, which is not from the makers of the server. Install the client programs of the server if the backup fails or misses something.", version);
    public static string TablesReadable(long tables) => LC.L(@"The user can read all {0} table(s).", tables);
    public static string TablesNotReadable(string message) => LC.L(@"The user cannot read every table. {0}", message);
    public static string DefinitionsReadable => LC.L(@"The user can read how the tables, views, triggers, events, functions and procedures it sees are created.");
    public static string DefinitionsNotReadable(string message) => LC.L(@"The user cannot read how everything in the database is created. {0}", message);
    public static string TablesVisible => LC.L(@"The user can see every table.");
    public static string TablesMayBeHidden => LC.L(@"The user was not found to have the SELECT privilege on the whole database. Tables the user cannot see are missing in the backup.");
    public static string TriggersVisible => LC.L(@"The user can see the triggers.");
    public static string TriggersMayBeHidden => LC.L(@"The user was not found to have the TRIGGER privilege on the database. Triggers the user cannot see are missing in the backup.");
    public static string RoutinesVisible => LC.L(@"The user can see the functions and procedures.");
    public static string RoutinesMayBeHidden => LC.L(@"The user was not found to have a privilege that shows the functions and procedures, such as SHOW_ROUTINE on MySQL, or SHOW CREATE ROUTINE on MariaDB. Functions and procedures the user cannot see are missing in the backup.");
    public static string Administrator => LC.L(@"The user has every privilege on the server. A backup only reads; use a user that can do no more than that.");
    public static string NotAdministrator => LC.L(@"The user does not have every privilege on the server.");
    public static string CanCreate => LC.L(@"The user can create tables in the database, which a restore of the whole database does.");
    public static string CannotCreate => LC.L(@"The user was not found to have the CREATE privilege on the database. A restore of the whole database needs that; loading rows into tables that exist does not.");
    public static string NoTables => LC.L(@"The database has no tables or views.");
    public static string HasTables(long tables) => LC.L(@"The database has {0} table(s) or view(s). A restore of the whole database stops unless it may replace what exists.", tables);
}
