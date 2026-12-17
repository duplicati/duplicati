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
using Duplicati.Library.Common.IO;
using Duplicati.WebserverCore.Dto;
using NUnit.Framework;

namespace Duplicati.UnitTest;

public partial class ServerApiIntegrationTests
{
    /// <summary>
    /// The restore page sends a folder or file that is unchecked below a checked folder with a
    /// leading minus, and it is not restored. What was not checked at all is not restored either
    /// (issue #8371)
    /// </summary>
    [Test]
    [Category("Integration")]
    public async Task ARestoreLeavesOutUncheckedPaths_Async()
    {
        foreach (var name in new[] { "site/index.txt", "site/skipped.txt", "site/uploads/image.txt", "site/uploads/2025/photo.txt", "site/uploads-old/kept.txt", "other/other.txt" })
        {
            var path = Path.Combine(this.DATAFOLDER, name.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, name);
        }

        await WithAuthenticatedServerAsync(async httpClient =>
        {
            const string passphrase = "integration-passphrase";
            var backupId = await CreateBackupAsync(httpClient, passphrase, $"Unchecked {Guid.NewGuid():N}").ConfigureAwait(false);
            await RunTaskAndWaitAsync(httpClient, $"/api/v1/backup/{backupId}/run").ConfigureAwait(false);

            var site = Util.AppendDirSeparator(Path.Combine(this.DATAFOLDER, "site"));
            var response = await httpClient.PostAsJsonAsync(
                $"/api/v1/backup/{backupId}/restore",
                new RestoreInputDto([site + "*", "-" + Util.AppendDirSeparator(site + "uploads") + "*", "-" + site + "skipped.txt"], passphrase, "now", this.RESTOREFOLDER, true, false, false, null, null),
                JsonOptions).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var task = await response.Content.ReadFromJsonAsync<TaskStartedDto>(JsonOptions).ConfigureAwait(false);
            var state = await WaitForTaskToFinishAsync(httpClient, task!.ID).ConfigureAwait(false);
            Assert.That(state.Status, Is.EqualTo("Completed"), state.ErrorMessage);

            var restored = Directory.GetFiles(this.RESTOREFOLDER, "*", SearchOption.AllDirectories).Select(File.ReadAllText);
            Assert.That(restored, Is.EquivalentTo(new[] { "site/index.txt", "site/uploads-old/kept.txt" }));
            Assert.That(Directory.GetDirectories(this.RESTOREFOLDER, "uploads", SearchOption.AllDirectories), Is.Empty);
        }).ConfigureAwait(false);
    }
}
