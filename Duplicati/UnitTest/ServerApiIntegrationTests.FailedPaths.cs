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
using System.Net.Http.Json;
using System.Threading.Tasks;
using Duplicati.WebserverCore.Dto.V2;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The web API tells which versions are not complete, and which files they lack (issue #2346)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ServerListsTheFilesABackupSkippedAsync()
    {
        File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "a");
        var skipped = Path.Combine(DATAFOLDER, "mail.pst");
        File.WriteAllText(skipped, "mail");

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            var backupId = await CreateBackupAsync(httpClient, "failed-paths-passphrase").ConfigureAwait(false);

            // Windows locks the file, other systems take away the permission to read it
            IDisposable? lockHandle = null;
            if (OperatingSystem.IsWindows())
                lockHandle = new FileStream(skipped, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            else
                File.SetUnixFileMode(skipped, UnixFileMode.None);
            try
            {
                await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);
            }
            finally
            {
                lockHandle?.Dispose();
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(skipped, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var filesetsResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-filesets", new ListFilesetsRequestDto { BackupId = backupId }, JsonOptions).ConfigureAwait(false);
            filesetsResponse.EnsureSuccessStatusCode();
            var filesets = await filesetsResponse.Content.ReadFromJsonAsync<ListFilesetsResponseDto>(JsonOptions).ConfigureAwait(false)
                           ?? throw new InvalidOperationException("list-filesets response was empty");
            var version = filesets.Data!.Single();
            Assert.That((version.SkippedPaths, version.IncompletePaths), Is.EqualTo(((long?)1, (long?)0)));

            var pathsResponse = await httpClient.PostAsJsonAsync("/api/v2/backup/list-failed-paths", new ListFailedPathsRequestDto { BackupId = backupId, Version = version.Version }, JsonOptions).ConfigureAwait(false);
            pathsResponse.EnsureSuccessStatusCode();
            var paths = await pathsResponse.Content.ReadFromJsonAsync<ListFailedPathsResponseDto>(JsonOptions).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("list-failed-paths response was empty");
            Assert.That(paths.Recorded, Is.True);
            Assert.That(paths.Paths.Select(x => (x.Path, x.Reason, x.InVersion)),
                Is.EqualTo(new[] { (skipped, OperatingSystem.IsWindows() ? "FileLocked" : "PermissionDenied", false) }));
        }).ConfigureAwait(false);
    }
}
