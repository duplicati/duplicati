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
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Duplicati.Library.Logging;
using NUnit.Framework;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores a file with revisions to the drive of a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleDriveRevisionRestoreTests
{
    /// <summary>
    /// A drive that records what is uploaded to its files
    /// </summary>
    private sealed class FakeDrive : GoogleRestoreFake
    {
        /// <summary>
        /// The contents uploaded to each file in order, by file name. The last one is the content of the file.
        /// </summary>
        public readonly Dictionary<string, List<string>> Uploads = [];

        /// <summary>
        /// The content of an upload to reject
        /// </summary>
        public string? RejectedContent;

        /// <summary>
        /// The number of uploads of the rejected content to accept before rejecting it
        /// </summary>
        public int AcceptedBeforeRejecting;

        private const string SESSION = "/session/";

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            const string UPLOAD = "/upload/drive/v3/files";
            switch (request.Method, request.Path)
            {
                case ("GET", "/drive/v3/files"):
                    var isFolderQuery = request.Query["q"]!.Contains("mimeType=");
                    return Json(new { files = isFolderQuery ? new[] { new { id = "restored", name = "Restored" } } : [] });

                case ("POST", UPLOAD):
                    var name = request.Json.GetProperty("name").GetString()!;
                    Uploads.Add(name, []);
                    return StartSession(name);

                case ("PATCH", _) when request.Path.StartsWith(UPLOAD, StringComparison.Ordinal):
                    return StartSession(request.Path[(UPLOAD.Length + 1)..]);

                case ("PUT", _) when request.Path.StartsWith(SESSION, StringComparison.Ordinal):
                    var content = Encoding.UTF8.GetString(request.Body);
                    if (content == RejectedContent && AcceptedBeforeRejecting-- <= 0)
                        return GoogleWorkspaceTestSupport.GoogleError(HttpStatusCode.BadRequest, "badRequest", "Rejected");
                    var fileName = request.Path[SESSION.Length..];
                    Uploads[fileName].Add(content);
                    return Json(new { id = fileName });

                default:
                    return null;
            }
        }

        private static HttpResponseMessage StartSession(string fileName)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Headers.Location = new Uri($"https://www.googleapis.com{SESSION}{fileName}");
            return response;
        }
    }

    /// <summary>
    /// Restores a file with revisions
    /// </summary>
    /// <param name="drive">The simulated drive</param>
    /// <param name="content">The current content</param>
    /// <param name="revisions">The ids and contents of the revisions, from oldest to newest</param>
    /// <returns>The ids of the warnings and errors written during the restore</returns>
    private static async Task<IEnumerable<string>> RestoreAsync(FakeDrive drive, string content, params (string Id, string Content)[] revisions)
    {
        var items = new List<GoogleRestoreTestSupport.Item>
        {
            new("Drive/file/", "DriveFile", null, new Dictionary<string, string?> { ["gsuite:Name"] = "file.txt", ["gsuite:MimeType"] = "text/plain" }),
            new("Drive/file/content", "DriveFileContent", Encoding.UTF8.GetBytes(content), new Dictionary<string, string?>())
        };
        if (revisions.Length > 0)
            items.Add(new("Drive/file/Revisions/", "DriveFileRevision", null, new Dictionary<string, string?>()));

        var modified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (var (id, revisionContent) in revisions)
        {
            items.Add(new($"Drive/file/Revisions/{id}", "DriveFileRevision", Encoding.UTF8.GetBytes(revisionContent),
                new Dictionary<string, string?> { ["CoreLastWritetime"] = modified.Ticks.ToString() }));
            modified = modified.AddDays(1);
        }

        var messages = await GoogleRestoreTestSupport.RestoreAsync(drive, false, items);
        Assert.That(drive.UnexpectedRequests, Is.Empty);
        return messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.Id);
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase("a", "b", "c")]
    [TestCase("c", "b", "a")]
    [TestCase("b", "c", "a")]
    public async Task RevisionsAreRestoredInTheOrderTheyWereMade(string first, string second, string third)
    {
        var drive = new FakeDrive();
        var problems = await RestoreAsync(drive, "newest", (first, "oldest"), (second, "middle"), (third, "newest"));

        Assert.That(problems, Is.Empty);
        Assert.That(drive.Uploads["file.txt"], Is.EqualTo(new[] { "newest", "oldest", "middle", "newest" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task CurrentContentIsRestoredWhenItIsNotInTheRevisions()
    {
        // The content of a revision can be refused during the backup
        var drive = new FakeDrive();
        var problems = await RestoreAsync(drive, "newest", ("a", "oldest"), ("b", "middle"));

        Assert.That(problems, Is.Empty);
        Assert.That(drive.Uploads["file.txt"].Last(), Is.EqualTo("newest"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task CurrentContentIsRestoredWhenARevisionFails()
    {
        var drive = new FakeDrive { RejectedContent = "middle" };
        var problems = await RestoreAsync(drive, "newest", ("a", "oldest"), ("b", "middle"));

        Assert.That(problems, Does.Contain("RestoreDriveFileRevisionFailed"));
        Assert.That(drive.Uploads["file.txt"].Last(), Is.EqualTo("newest"));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task FailingToRestoreTheCurrentContentDoesNotFailTheFile()
    {
        // The file is created with the current content, and only the upload after the revisions is refused
        var drive = new FakeDrive { RejectedContent = "newest", AcceptedBeforeRejecting = 1 };
        var problems = (await RestoreAsync(drive, "newest", ("a", "oldest"), ("b", "middle"))).ToList();

        Assert.That(problems, Does.Contain("RestoreDriveFileCurrentContentFailed"));
        Assert.That(problems, Does.Not.Contain("RestoreDriveFilesFailed"));
        Assert.That(drive.Uploads["file.txt"], Is.EqualTo(new[] { "newest", "oldest", "middle" }));
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task FileWithoutRevisionsIsUploadedOnce()
    {
        var drive = new FakeDrive();
        var problems = await RestoreAsync(drive, "content");

        Assert.That(problems, Is.Empty);
        Assert.That(drive.Uploads["file.txt"], Is.EqualTo(new[] { "content" }));
    }
}
