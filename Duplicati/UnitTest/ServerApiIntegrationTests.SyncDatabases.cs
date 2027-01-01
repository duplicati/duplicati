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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// Finds the sync databases of the secondary destinations of a job, which are next to its database
    /// </summary>
    private static string[] SyncDatabasesOf(string dbPath)
        => Directory.GetFiles(Path.GetDirectoryName(dbPath)!, Path.GetFileNameWithoutExtension(dbPath) + "-sync-*.sqlite")
            .Select(x => Path.GetFileName(x))
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

    /// <summary>
    /// Deleting a job with its database also deletes the sync databases of its secondary destinations
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("DeleteRemoteDestinations")]
    public async Task DeletingAJobWithItsDatabaseDeletesTheSyncDatabases_Async()
    {
        var (primary, first, second) = PrepareDestinationFolders();

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithSecondaryDestinationsAsync(httpClient, primary, first, second).ConfigureAwait(false);
            var dbPath = await GetDatabasePathAsync(httpClient, backupId).ConfigureAwait(false);
            Assert.That(SyncDatabasesOf(dbPath), Has.Length.EqualTo(2), "Each secondary destination should have a sync database");

            // Another job keeps its databases
            var otherPrimary = primary.TrimEnd(Path.DirectorySeparatorChar) + $"-other-{Guid.NewGuid():N}";
            Directory.CreateDirectory(otherPrimary);
            var otherId = await CreateBackupWithSecondaryDestinationsAsync(httpClient, otherPrimary, null, null, "other-destination").ConfigureAwait(false);
            var otherDbPath = await GetDatabasePathAsync(httpClient, otherId).ConfigureAwait(false);
            var otherSync = SyncDatabasesOf(otherDbPath);
            Assert.That(otherSync, Has.Length.EqualTo(1));

            var state = await DeleteAndWaitAsync(httpClient, backupId, "delete-local-db=true").ConfigureAwait(false);
            Assert.That(state.Status, Is.EqualTo("Completed").IgnoreCase, state.ErrorMessage);

            Assert.That(File.Exists(dbPath), Is.False, "The database should be deleted");
            Assert.That(SyncDatabasesOf(dbPath), Is.Empty, "The sync databases should be deleted with the database");
            Assert.That(File.Exists(otherDbPath), Is.True);
            Assert.That(SyncDatabasesOf(otherDbPath), Is.EqualTo(otherSync), "The databases of another job should be kept");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Deleting a job without its database keeps the sync databases as well
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("DeleteRemoteDestinations")]
    public async Task DeletingAJobWithoutItsDatabaseKeepsTheSyncDatabases_Async()
    {
        var (primary, first, second) = PrepareDestinationFolders();

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithSecondaryDestinationsAsync(httpClient, primary, first, second).ConfigureAwait(false);
            var dbPath = await GetDatabasePathAsync(httpClient, backupId).ConfigureAwait(false);
            var before = SyncDatabasesOf(dbPath);
            Assert.That(before, Has.Length.EqualTo(2));

            var state = await DeleteAndWaitAsync(httpClient, backupId, "delete-local-db=false").ConfigureAwait(false);
            Assert.That(state.Status, Is.EqualTo("Completed").IgnoreCase, state.ErrorMessage);

            Assert.That(File.Exists(dbPath), Is.True);
            Assert.That(SyncDatabasesOf(dbPath), Is.EqualTo(before));
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Moving the database of a job takes the sync databases of its secondary destinations along,
    /// under the new name, so the next backup finds them
    /// </summary>
    [Test]
    [Category("Integration")]
    [Category("DeleteRemoteDestinations")]
    public async Task MovingTheDatabaseOfAJobMovesTheSyncDatabases_Async()
    {
        var (primary, first, second) = PrepareDestinationFolders();

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupWithSecondaryDestinationsAsync(httpClient, primary, first, second).ConfigureAwait(false);
            var dbPath = await GetDatabasePathAsync(httpClient, backupId).ConfigureAwait(false);
            var before = SyncDatabasesOf(dbPath);
            Assert.That(before, Has.Length.EqualTo(2));

            var newFolder = primary.TrimEnd(Path.DirectorySeparatorChar) + $"-databases-{Guid.NewGuid():N}";
            Directory.CreateDirectory(newFolder);
            var newPath = Path.Combine(newFolder, "moved.sqlite");

            var response = await httpClient.PostAsJsonAsync($"/api/v1/backup/{backupId}/movedb", new UpdateDbPathInputDto(newPath), JsonOptions).ConfigureAwait(false);
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync().ConfigureAwait(false));

            Assert.That(File.Exists(newPath), Is.True);
            Assert.That(SyncDatabasesOf(dbPath), Is.Empty, "No sync database should be left at the old place");
            var expected = before.Select(x => "moved" + x[Path.GetFileNameWithoutExtension(dbPath).Length..]).OrderBy(x => x, StringComparer.Ordinal).ToArray();
            Assert.That(SyncDatabasesOf(newPath), Is.EqualTo(expected), "The sync databases should have the name of the new database");

            // The next backup uses the moved databases
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            Assert.That(SyncDatabasesOf(newPath), Is.EqualTo(expected));
            Assert.That(SyncDatabasesOf(dbPath), Is.Empty);
        }).ConfigureAwait(false);
    }
}
