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

using System.CommandLine;
using System.Text.Json;

namespace Duplicati.CommandLine.ServerUtil.Commands;

/// <summary>
/// Saves a log of the server to a file
/// </summary>
public static class ExportLog
{
    /// <summary>
    /// The logs that can be exported
    /// </summary>
    public enum LogKind
    {
        /// <summary>The results of the operations of a backup</summary>
        Job,
        /// <summary>The requests a backup made to its destination</summary>
        Remote,
        /// <summary>The errors and warnings stored by the server</summary>
        Stored
    }

    /// <summary>
    /// The number of entries to ask for at a time, the most the server returns
    /// </summary>
    internal const int PageSize = 500;

    public static Command Create()
    {
        var logArgument = new Argument<LogKind>("log")
        {
            Description = "The log to export: job (the results of a backup), remote (the requests a backup made to its destination) or stored (the errors and warnings stored by the server)",
            Arity = ArgumentArity.ExactlyOne
        };
        var backupArgument = new Argument<string?>("backup")
        {
            Description = "The backup of a job or remote log, either ID or exact name (case-insensitive)",
            Arity = ArgumentArity.ZeroOrOne
        };
        var outputOption = new Option<FileInfo?>("--output")
        {
            Description = "The file to write the log to, as JSON. Defaults to a file named after the log and the time in the current folder",
            DefaultValueFactory = _ => null
        };
        var overwriteOption = new Option<bool>("--overwrite")
        {
            Description = "Flag toggling the overwriting of an existing file"
        };

        var cmd = new Command("export-log", "Export all the entries of a log to a file")
        {
            logArgument,
            backupArgument,
            outputOption,
            overwriteOption
        };
        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var settings = SettingsBinder.GetSettings(parseResult);
            var output = OutputInterceptorBinder.GetConsoleInterceptor(parseResult);
            var kind = parseResult.GetValue(logArgument);
            var backup = parseResult.GetValue(backupArgument);
            var file = parseResult.GetValue(outputOption);
            var overwrite = parseResult.GetValue(overwriteOption);

            if (kind == LogKind.Stored && !string.IsNullOrWhiteSpace(backup))
                throw new UserReportedException("The stored log is the log of the server, so it takes no backup");
            if (kind != LogKind.Stored && string.IsNullOrWhiteSpace(backup))
                throw new UserReportedException($"The {kind.ToString().ToLowerInvariant()} log needs the ID or name of a backup");

            var connection = await settings.GetConnectionAsync(output);

            string? backupId = null;
            if (kind != LogKind.Stored)
            {
                var matchingBackup = (await connection.ListBackupsAsync())
                    .FirstOrDefault(b => string.Equals(b.Name, backup, StringComparison.OrdinalIgnoreCase) || string.Equals(b.ID, backup))
                    ?? throw new UserReportedException("No backup found with supplied ID or name");
                backupId = matchingBackup.ID;
            }

            file ??= new FileInfo(Path.Combine(Directory.GetCurrentDirectory(),
                $"duplicati-{kind.ToString().ToLowerInvariant()}-log{(backupId == null ? "" : $"-backup-{backupId}")}-{DateTime.Now:yyyyMMdd'T'HHmmss}.json"));
            if (file.Exists && !overwrite)
                throw new UserReportedException($"The file {file.FullName} exists, use --overwrite to replace it");

            var entries = await ReadAllAsync(connection, kind, backupId, output.AppendConsoleMessage, cancellationToken);

            file.Directory?.Create();
            await using (var fs = file.Create())
                await JsonSerializer.SerializeAsync(fs, entries, new JsonSerializerOptions { WriteIndented = true }, cancellationToken);

            output.AppendConsoleMessage($"Exported {entries.Count} entr{(entries.Count == 1 ? "y" : "ies")} to {file.FullName}");
            output.AppendCustomObject("ExportedLog", new { Log = kind.ToString(), BackupId = backupId, Entries = entries.Count, File = file.FullName });
            output.SetResult(true);
        });
        return cmd;
    }

    /// <summary>
    /// Reads all the entries of a log, newest first, a page at a time
    /// </summary>
    /// <param name="connection">The connection to the server</param>
    /// <param name="kind">The log to read</param>
    /// <param name="backupId">The ID of the backup, for a job or remote log</param>
    /// <param name="warn">Where to report entries that could not be read</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The entries, as the server sent them</returns>
    internal static async Task<List<JsonElement>> ReadAllAsync(Connection connection, LogKind kind, string? backupId, Action<string> warn, CancellationToken cancellationToken)
    {
        var (path, field) = kind switch
        {
            LogKind.Job => ($"backup/{Uri.EscapeDataString(backupId!)}/log", "ID"),
            LogKind.Remote => ($"backup/{Uri.EscapeDataString(backupId!)}/remotelog", "ID"),
            _ => ("logdata/log", "Timestamp")
        };
        // The job and remote logs are paged by their ID, which is unique. The stored log has no ID
        // and is paged by the time in seconds, which several entries can share.
        var unique = kind != LogKind.Stored;

        var result = new List<JsonElement>();
        long? offset = null;
        // The time of the oldest entries taken, when the next page returns all the entries of that time again
        long? repeated = null;
        while (true)
        {
            var page = await connection.GetLogPageAsync(path, offset, PageSize, cancellationToken);

            // The page starts with all the entries of that time, so the ones taken before are replaced
            if (repeated.HasValue)
                while (result.Count > 0 && Value(result[^1], field) == repeated.Value)
                    result.RemoveAt(result.Count - 1);

            result.AddRange(page);
            if (page.Count < PageSize)
                return result;

            var last = Value(page[^1], field);
            if (unique)
            {
                offset = last;
            }
            else if (page.All(x => Value(x, field) == last))
            {
                // A full page of entries of the same second: the server cannot return more of them,
                // so continue with the older entries
                warn($"The server returned at most {PageSize} entries stored at {DateTimeOffset.FromUnixTimeSeconds(last):u}, others from that second are not exported");
                offset = last;
                repeated = null;
            }
            else
            {
                // The server returns the entries before the offset, so asking for the entries before
                // the next second returns all the entries of the last second, of which only some may
                // be on this page
                offset = last + 1;
                repeated = last;
            }
        }
    }

    /// <summary>
    /// Gets the value of the paging field of an entry
    /// </summary>
    /// <param name="entry">The entry</param>
    /// <param name="field">The paging field</param>
    /// <returns>The value of the field</returns>
    private static long Value(JsonElement entry, string field)
        => entry.GetProperty(field).GetInt64();
}
