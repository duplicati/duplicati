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
/// Restores files with the same name to the drive of a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleDriveSameNameRestoreTests
{
    /// <summary>
    /// A drive where all files have the same name
    /// </summary>
    private sealed class FakeDrive : GoogleRestoreFake
    {
        /// <summary>
        /// The contents of the files
        /// </summary>
        public readonly List<string> Files = [];

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/drive/v3/files"):
                    if (request.Query["q"]!.Contains("mimeType="))
                        return Json(new { files = new[] { new { id = "restored", name = "Restored" } } });
                    return Json(new { files = Files.Select((x, i) => new { id = $"file{i}", name = "notes.txt", size = x.Length.ToString() }) });

                case ("POST", "/upload/drive/v3/files"):
                    var response = new HttpResponseMessage(HttpStatusCode.OK);
                    response.Headers.Location = new Uri("https://www.googleapis.com/session");
                    return response;

                case ("PUT", "/session"):
                    Files.Add(Encoding.UTF8.GetString(request.Body));
                    return Json(new { id = $"file{Files.Count - 1}" });

                default:
                    return null;
            }
        }
    }

    [Test]
    [Category("GoogleWorkspace")]
    public async Task FilesWithTheSameNameAndSizeAreAllRestored()
    {
        var contents = new[] { "first", "other", "third" };
        var items = contents.SelectMany((x, i) => new GoogleRestoreTestSupport.Item[]
        {
            new($"Drive/file{i}/", "DriveFile", null, new Dictionary<string, string?> { ["gsuite:Name"] = "notes.txt", ["gsuite:MimeType"] = "text/plain" }),
            new($"Drive/file{i}/content", "DriveFileContent", Encoding.UTF8.GetBytes(x), new Dictionary<string, string?>())
        }).ToList();

        var drive = new FakeDrive();
        var messages = await GoogleRestoreTestSupport.RestoreAsync(drive, false, items);
        Assert.That(messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.FormattedMessage), Is.Empty);
        Assert.That(drive.UnexpectedRequests, Is.Empty);
        Assert.That(drive.Files, Is.EquivalentTo(contents));

        await GoogleRestoreTestSupport.RestoreAsync(drive, false, items);
        Assert.That(drive.Files, Has.Count.EqualTo(contents.Length), "Files from an earlier restore are not restored again");
    }
}
