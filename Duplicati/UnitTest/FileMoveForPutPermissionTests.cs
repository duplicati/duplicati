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

using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading.Tasks;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Temporary files can only be read by the current user. With --use-move-for-put the file backend
    /// moves them to the destination, and a move inside a volume keeps the permissions of the file,
    /// so the backup files did not get the permissions of the destination folder.
    /// </summary>
    [TestFixture]
    [Platform("Win")]
    [SupportedOSPlatform("windows")]
    public class FileMoveForPutPermissionTests : BasicSetupHelper
    {
        /// <summary>
        /// An account that is given access to the destination folder, and that has no access to temporary files
        /// </summary>
        private static readonly SecurityIdentifier OTHER_ACCOUNT = new SecurityIdentifier(WellKnownSidType.NetworkServiceSid, null);

        [Test]
        [TestCase(true)]
        [TestCase(false)]
        public async Task BackupFilesGetThePermissionsOfTheDestinationFolder(bool moveForPut)
        {
            // The temporary folder is on the volume of the destination, so a move does not copy the file
            var tempFolder = Path.Combine(BASEFOLDER, "move-for-put-temp");
            Directory.CreateDirectory(tempFolder);
            try
            {
                var folder = new DirectoryInfo(TARGETFOLDER);
                var folderSecurity = folder.GetAccessControl();
                folderSecurity.AddAccessRule(new FileSystemAccessRule(OTHER_ACCOUNT, FileSystemRights.Read, InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
                folder.SetAccessControl(folderSecurity);

                File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
                var opts = TestOptions.Expand(new { use_move_for_put = moveForPut, tempdir = tempFolder });
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, opts, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

                var files = Directory.GetFiles(TARGETFOLDER);
                Assert.GreaterOrEqual(files.Length, 3, "The backup should have made a dblock, a dindex and a dlist file");

                foreach (var file in files)
                {
                    var security = new FileInfo(file).GetAccessControl();
                    var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
                    var name = Path.GetFileName(file);

                    Assert.IsFalse(security.AreAccessRulesProtected, $"{name} does not inherit from the destination folder");
                    Assert.IsTrue(
                        rules.Any(x => x.IsInherited && x.AccessControlType == AccessControlType.Allow && x.IdentityReference.Equals(OTHER_ACCOUNT) && x.FileSystemRights.HasFlag(FileSystemRights.Read)),
                        $"{name} cannot be read by the account that can read the destination folder");
                    Assert.IsFalse(rules.Any(x => !x.IsInherited), $"{name} has permissions that do not come from the destination folder");
                }
            }
            finally
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
            }
        }
    }

    /// <summary>
    /// Temporary files have the mode 600. On Linux and macOS a move and a copy keep the mode of the file,
    /// so the backup files did not get the mode that a file written to the destination gets.
    /// </summary>
    [TestFixture]
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public class FileMoveForPutModeTests : BasicSetupHelper
    {
        [Test]
        [TestCase(true, false)]
        [TestCase(false, true)]
        [TestCase(false, false)]
        public async Task BackupFilesGetTheModeOfANewFile(bool moveForPut, bool disableStreaming)
        {
            var tempFolder = Path.Combine(BASEFOLDER, "move-for-put-temp");
            Directory.CreateDirectory(tempFolder);
            try
            {
                // The mode that the umask gives a new file
                var probe = Path.Combine(tempFolder, "probe");
                File.WriteAllText(probe, "");
                var expected = File.GetUnixFileMode(probe);
                File.Delete(probe);

                File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
                var opts = TestOptions.Expand(new { use_move_for_put = moveForPut, disable_streaming_transfers = disableStreaming, tempdir = tempFolder });
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, opts, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

                var files = Directory.GetFiles(TARGETFOLDER);
                Assert.GreaterOrEqual(files.Length, 3, "The backup should have made a dblock, a dindex and a dlist file");

                foreach (var file in files)
                    Assert.AreEqual(expected, File.GetUnixFileMode(file), $"{Path.GetFileName(file)} does not have the mode of a new file");
            }
            finally
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
            }
        }
    }
}
