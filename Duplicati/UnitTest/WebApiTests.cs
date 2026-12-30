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

using NUnit.Framework;
using Duplicati.Library.Backend.WebApi;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{

    public static class WebApiUrlTests
    {
        [Test]
        [Category("WebApi")]
        public static void GoogleCloudPutUrl()
        {
            string bucketId = "my_bucket";
            string putUrl = $"https://www.googleapis.com/upload/storage/v1/b/{bucketId}/o?uploadType=resumable";
            Assert.AreEqual(putUrl, GoogleCloudStorage.PutUrl(null, bucketId));
        }

        [Test]
        [Category("WebApi")]
        public static void CreateFolderUrl()
        {
            var url = "https://www.googleapis.com/drive/v3/files?supportsAllDrives=true";
            Assert.AreEqual(url, GoogleDrive.CreateFolderUrl());
        }

        [Test]
        [Category("WebApi")]
        public static void AboutInfoUrl()
        {
            // Version 3 answers about.get only with the fields named
            var url = "https://www.googleapis.com/drive/v3/about?fields=storageQuota%28limit%2Cusage%29";
            Assert.AreEqual(url, GoogleDrive.AboutInfoUrl());
        }

        [Test]
        [Category("WebApi")]
        public static void ListUrlOfTheUsersDrive()
        {
            var url = "https://www.googleapis.com/drive/v3/files?q=trashed%3Dfalse&fields=nextPageToken%2Cfiles%28id%2Cname%2CmimeType%2Csize%2CcreatedTime%2CmodifiedTime%29&pageSize=1000&supportsAllDrives=true";
            Assert.AreEqual(url, GoogleDrive.ListUrl("trashed=false", null));
        }

        [Test]
        [Category("WebApi")]
        public static void ListUrlOfASharedDrive()
        {
            var url = "https://www.googleapis.com/drive/v3/files?q=trashed%3Dfalse&fields=nextPageToken%2Cfiles%28id%2Cname%2CmimeType%2Csize%2CcreatedTime%2CmodifiedTime%29&pageSize=1000&supportsAllDrives=true&includeItemsFromAllDrives=true&driveId=id&corpora=drive&pageToken=next";
            Assert.AreEqual(url, GoogleDrive.ListUrl("trashed=false", "id", "next"));
        }

        [Test]
        [Category("WebApi")]
        public static void PutUrl()
        {
            var fields = "fields=id%2Cname%2CmimeType%2Csize%2CcreatedTime%2CmodifiedTime";
            Assert.AreEqual($"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable&supportsAllDrives=true&{fields}", GoogleDrive.PutUrl(null));
            Assert.AreEqual($"https://www.googleapis.com/upload/drive/v3/files/file-1?uploadType=resumable&supportsAllDrives=true&{fields}", GoogleDrive.PutUrl("file-1"));
        }
    }
}
