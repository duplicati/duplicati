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

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Backend;
using Duplicati.Library.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Dropbox answers every error of a call with 409, also when nothing is missing, so the error
/// has to be read from the body. No network: the API is a stub.
/// </summary>
[TestFixture]
[Category("Backend")]
public class DropboxErrorTests
{
    private const string MissingPath = """{"error_summary":"path/not_found/..","error":{".tag":"path","path":{".tag":"not_found"}}}""";
    private const string MissingLookup = """{"error_summary":"path_lookup/not_found/.","error":{".tag":"path_lookup","path_lookup":{".tag":"not_found"}}}""";
    private const string MissingSource = """{"error_summary":"from_lookup/not_found/","error":{".tag":"from_lookup","from_lookup":{".tag":"not_found"}}}""";
    private const string FolderConflict = """{"error_summary":"path/conflict/folder/..","error":{".tag":"path","path":{".tag":"conflict","conflict":{".tag":"folder"}}}}""";
    private const string FileConflict = """{"error_summary":"path/conflict/file/...","error":{".tag":"path","path":{".tag":"conflict","conflict":{".tag":"file"}}}}""";
    private const string NoSpace = """{"error_summary":"path/insufficient_space/","error":{".tag":"path","path":{".tag":"insufficient_space"}}}""";
    private const string NotAllowed = """{"error_summary":"path_write/no_write_permission/","error":{".tag":"path_write","path_write":{".tag":"no_write_permission"}}}""";

    /// <summary>
    /// Opens upload sessions, and answers everything else with an error
    /// </summary>
    private sealed class ErrorHandler(string error) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var started = request.RequestUri!.AbsolutePath.EndsWith("/upload_session/start", StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(started ? HttpStatusCode.OK : HttpStatusCode.Conflict)
            {
                Content = new StringContent(started ? """{"session_id":"1"}""" : error, Encoding.UTF8, "application/json"),
                RequestMessage = request
            });
        }
    }

    /// <summary>
    /// Runs one operation on a Dropbox that answers with an error, and returns what it throws
    /// </summary>
    private static Exception? Catch(string error, Func<Dropbox, Task> operation)
    {
        // No colon in the authid, so the token is used directly and no OAuth call is made
        using var backend = new Dropbox("dropbox://Backup", new Dictionary<string, string?>
        {
            ["authid"] = "test-authid",
            ["oauth-url"] = "http://oauth.invalid/token"
        }, new HttpClient(new ErrorHandler(error)));

        return Assert.CatchAsync(() => operation(backend));
    }

    private static Task CreateFolder(Dropbox backend) => backend.CreateFolderAsync(CancellationToken.None);
    private static Task List(Dropbox backend) => backend.ListAsync(CancellationToken.None).ToListAsync().AsTask();
    private static Task Put(Dropbox backend) => backend.PutAsync("file", new MemoryStream(new byte[10]), CancellationToken.None);
    private static Task Get(Dropbox backend) => backend.GetAsync("file", new MemoryStream(), CancellationToken.None);
    private static Task Delete(Dropbox backend) => backend.DeleteAsync("file", CancellationToken.None);
    private static Task Rename(Dropbox backend) => backend.RenameAsync("file", "other", CancellationToken.None);

    [Test]
    public void CreatingAFolderThatIsThereSaysSo()
        => Assert.That(Catch(FolderConflict, CreateFolder), Is.TypeOf<FolderAreadyExistedException>());

    [Test]
    public void AFileWithTheNameOfTheFolderIsNotTheFolder()
    {
        var ex = Catch(FileConflict, CreateFolder);
        Assert.That(ex, Is.TypeOf<DropboxException>());
        Assert.That(ex!.Message, Does.Contain("path/conflict/file"));
    }

    [Test]
    public void AnUploadOrADeleteThatIsRefusedIsNotAMissingFile()
    {
        var put = Catch(NoSpace, Put);
        Assert.That(put, Is.TypeOf<DropboxException>());
        Assert.That(put!.Message, Does.Contain("insufficient_space"));

        Assert.That(Catch(NotAllowed, Delete), Is.TypeOf<DropboxException>());
    }

    [Test]
    public void AMissingFolderOrFileIsStillReportedAsMissing()
    {
        Assert.That(Catch(MissingPath, List), Is.TypeOf<FolderMissingException>());
        Assert.That(Catch(MissingPath, Get), Is.TypeOf<FileMissingException>());
        Assert.That(Catch(MissingLookup, Delete), Is.TypeOf<FileMissingException>());
        Assert.That(Catch(MissingSource, Rename), Is.TypeOf<FolderMissingException>());
    }
}
