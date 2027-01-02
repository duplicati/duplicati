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
using System.Threading.Tasks;
using Duplicati.Library.Main.Volumes;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest;

public class Issue5196 : BasicSetupHelper
{
    [Test]
    [Category("Targeted")]
    public async Task RunCommandsAsync()
    {
        List<Library.Interface.IListResultFileset> versions;

        var testopts = TestOptions;
        testopts["upload-unchanged-backups"] = "true";
        testopts["blocksize"] = "50kb";

        var data = new byte[1024 * 1024 * 10];
        File.WriteAllBytes(Path.Combine(DATAFOLDER, "a"), data);
        using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
        {
            var r = await c.BackupAsync(new string[] { DATAFOLDER });
            Assert.AreEqual(0, r.Errors.Count());
            Assert.AreEqual(0, r.Warnings.Count());
            Assert.AreEqual(1, r.AddedFiles);
            // A completed backup always reports backend statistics
            var pr = (Library.Interface.IParsedBackendStatistics)r.BackendStatistics!;
            if (pr.KnownFileSize == 0 || pr.KnownFileCount != 3 || pr.BackupListCount != 1)
                throw new Exception(string.Format("Failed to get stats from remote backend: {0}, {1}, {2}", pr.KnownFileSize, pr.KnownFileCount, pr.BackupListCount));

            System.Threading.Thread.Sleep(3000);

            r = await c.BackupAsync(new string[] { DATAFOLDER });
            Assert.AreEqual(0, r.Errors.Count());
            Assert.AreEqual(0, r.Warnings.Count());
            // A completed backup always reports backend statistics
            pr = (Library.Interface.IParsedBackendStatistics)r.BackendStatistics!;
            if (pr.KnownFileSize == 0 || pr.KnownFileCount != 4 || pr.BackupListCount != 2)
                throw new Exception(string.Format("Failed to get stats from remote backend: {0}, {1}, {2}", pr.KnownFileSize, pr.KnownFileCount, pr.BackupListCount));

            versions = (await c.ListAsync()).Filesets.ToList();
        }


        using (var tempDbPath = new Library.Utility.TempFile())
        {
            testopts["dbpath"] = tempDbPath;
            testopts["repair-only-paths"] = "true";
            testopts.Remove("blocksize");

            testopts["time"] = Library.Utility.Utility.SerializeDateTime(versions[0].Time);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                await c.UpdateDatabaseWithVersionsAsync();

            testopts["time"] = Library.Utility.Utility.SerializeDateTime(versions[1].Time);
            using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                await c.UpdateDatabaseWithVersionsAsync();

            File.Delete(tempDbPath);
            testopts["repair-only-paths"] = "true";
            testopts["blocksize"] = "25kb";
            try
            {
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, testopts, null))
                    await c.UpdateDatabaseWithVersionsAsync();
                throw new Exception("Expected an exception when changing blocksize");
            }
            catch (InvalidManifestException)
            {
            }
        }
    }
}
