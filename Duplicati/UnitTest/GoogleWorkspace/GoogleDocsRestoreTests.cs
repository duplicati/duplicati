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
using Duplicati.Proprietary.GoogleWorkspace;
using NUnit.Framework;

namespace Duplicati.UnitTest.GoogleWorkspace;

/// <summary>
/// Restores Google Workspace files to the drive of a user of a simulated tenant
/// </summary>
[NonParallelizable]
public class GoogleDocsRestoreTests
{
    /// <summary>
    /// A drive that records the type of the created files
    /// </summary>
    private sealed class FakeDrive : GoogleRestoreFake
    {
        /// <summary>
        /// The MIME types the files were created with, <c>null</c> if the type is left to Drive
        /// </summary>
        public readonly List<string?> CreatedTypes = [];

        /// <summary>
        /// The error files with a Google type are refused with after the upload, <c>null</c> to accept them
        /// </summary>
        public (HttpStatusCode Status, string Reason)? ConversionError;

        /// <summary>
        /// The uploaded contents
        /// </summary>
        public readonly List<string> Contents = [];

        protected override HttpResponseMessage? Answer(GoogleRestoreRequest request)
        {
            switch (request.Method, request.Path)
            {
                case ("GET", "/drive/v3/files"):
                    var isFolderQuery = request.Query["q"]!.Contains("mimeType=");
                    return Json(new { files = isFolderQuery ? new[] { new { id = "restored", name = "Restored" } } : [] });

                case ("POST", "/upload/drive/v3/files"):
                    CreatedTypes.Add(request.Json.TryGetProperty("mimeType", out var type) ? type.GetString() : null);
                    var response = new HttpResponseMessage(HttpStatusCode.OK);
                    response.Headers.Location = new Uri("https://www.googleapis.com/session");
                    return response;

                case ("PUT", "/session"):
                    if (ConversionError is { } error && CreatedTypes[^1] != null)
                        return GoogleWorkspaceTestSupport.GoogleError(error.Status, error.Reason, "The file is refused");
                    Contents.Add(Encoding.UTF8.GetString(request.Body));
                    return Json(new { id = "created" });

                default:
                    return null;
            }
        }
    }

    /// <summary>
    /// Restores one file
    /// </summary>
    /// <returns>The ids of the warnings and errors written during the restore</returns>
    private static async Task<IEnumerable<string>> RestoreAsync(FakeDrive drive, string originalType)
    {
        var messages = await GoogleRestoreTestSupport.RestoreAsync(drive, false,
        [
            new("Drive/file/", "DriveFile", null, new Dictionary<string, string?> { ["gsuite:Name"] = "My file", ["gsuite:MimeType"] = originalType }),
            new("Drive/file/content", "DriveFileContent", Encoding.UTF8.GetBytes("exported"), new Dictionary<string, string?>())
        ]);

        Assert.That(drive.UnexpectedRequests, Is.Empty);
        return messages.Where(x => x.Level >= LogMessageType.Warning).Select(x => x.Id);
    }

    [Test]
    [Category("GoogleWorkspace")]
    [TestCase(GoogleMimeTypes.Document, GoogleMimeTypes.Document)]
    [TestCase(GoogleMimeTypes.Spreadsheet, GoogleMimeTypes.Spreadsheet)]
    [TestCase(GoogleMimeTypes.Presentation, GoogleMimeTypes.Presentation)]
    // A drawing is exported to PDF, which cannot become a drawing again
    [TestCase("application/vnd.google-apps.drawing", null)]
    [TestCase("text/plain", null)]
    public async Task FileIsCreatedWithTheTypeDriveCanConvertTo(string originalType, string? expectedType)
    {
        var drive = new FakeDrive();
        Assert.That(await RestoreAsync(drive, originalType), Is.Empty);
        Assert.That(drive.CreatedTypes, Is.EqualTo(new[] { expectedType }));
        Assert.That(drive.Contents, Is.EqualTo(new[] { "exported" }));
    }

    [Category("GoogleWorkspace")]
    [TestCase(HttpStatusCode.BadRequest, "conversionUnsupportedConversionPath")]
    [TestCase(HttpStatusCode.RequestEntityTooLarge, "uploadTooLarge")]
    // A 5xx is also taken for the conversion, but it is retried for minutes first, so it is not tried here
    public async Task FileThatCannotBeConvertedIsRestoredAsExported(HttpStatusCode status, string reason)
    {
        var drive = new FakeDrive { ConversionError = (status, reason) };
        Assert.That(await RestoreAsync(drive, GoogleMimeTypes.Document), Is.EqualTo(new[] { "ImportGoogleWorkspaceFileNotConverted" }));
        Assert.That(drive.CreatedTypes, Is.EqualTo(new[] { GoogleMimeTypes.Document, null }));
        Assert.That(drive.Contents, Is.EqualTo(new[] { "exported" }));
    }

    [Category("GoogleWorkspace")]
    [TestCase(HttpStatusCode.Forbidden, "storageQuotaExceeded")]
    [TestCase(HttpStatusCode.NotFound, "notFound")]
    public async Task ErrorThatIsNotAboutTheConversionFailsTheFile(HttpStatusCode status, string reason)
    {
        var drive = new FakeDrive { ConversionError = (status, reason) };
        Assert.That(await RestoreAsync(drive, GoogleMimeTypes.Document), Has.Member("RestoreDriveFilesFailed").And.No.Member("ImportGoogleWorkspaceFileNotConverted"));
        Assert.That(drive.CreatedTypes, Is.EqualTo(new[] { GoogleMimeTypes.Document }));
        Assert.That(drive.Contents, Is.Empty);
    }
}
