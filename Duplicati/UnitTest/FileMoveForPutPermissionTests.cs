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
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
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

        /// <summary>
        /// A folder can have permissions that only apply to the folder itself. A file that is set to inherit
        /// from such a folder, with no permissions of its own, is left with an empty list that denies all access.
        /// </summary>
        [Test]
        public async Task MovedFilesCanBeReadInAFolderWithNothingToInherit()
        {
            var tempFolder = Path.Combine(BASEFOLDER, "move-for-put-temp");
            Directory.CreateDirectory(tempFolder);
            try
            {
                var currentUser = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current user has no identifier");
                var folderSecurity = new DirectorySecurity();
                folderSecurity.SetAccessRuleProtection(true, false);
                foreach (var account in new[] { currentUser, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null) })
                    folderSecurity.AddAccessRule(new FileSystemAccessRule(account, FileSystemRights.FullControl, InheritanceFlags.None, PropagationFlags.None, AccessControlType.Allow));
                new DirectoryInfo(TARGETFOLDER).SetAccessControl(folderSecurity);

                File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
                var opts = TestOptions.Expand(new { use_move_for_put = true, tempdir = tempFolder });
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, opts, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

                var files = Directory.GetFiles(TARGETFOLDER);
                Assert.GreaterOrEqual(files.Length, 3, "The backup should have made a dblock, a dindex and a dlist file");

                foreach (var file in files)
                {
                    var rules = new FileInfo(file).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
                    Assert.IsTrue(
                        rules.Any(x => x.AccessControlType == AccessControlType.Allow && x.IdentityReference.Equals(currentUser) && x.FileSystemRights.HasFlag(FileSystemRights.Read)),
                        $"{Path.GetFileName(file)} cannot be read by the user that made the backup");
                    using (File.OpenRead(file))
                    { /* The file can be opened */ }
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

        /// <summary>
        /// The extended attribute that holds the access control list of a file on Linux
        /// </summary>
        private const string ACL_ATTRIBUTE = "system.posix_acl_access";

        /// <summary>
        /// The extended attribute that holds the access control list that new files in a folder get on Linux
        /// </summary>
        private const string DEFAULT_ACL_ATTRIBUTE = "system.posix_acl_default";

        /// <summary>
        /// Builds the value of an access control list attribute
        /// </summary>
        /// <param name="entries">The entries, in the order the kernel requires, with -1 as the id of an entry without one</param>
        /// <returns>The value of the attribute</returns>
        private static byte[] BuildAcl(params (ushort Tag, ushort Permissions, int Id)[] entries)
        {
            using var stream = new MemoryStream();
            using (var writer = new BinaryWriter(stream))
            {
                // The version of the format
                writer.Write((uint)2);
                foreach (var (tag, permissions, id) in entries)
                {
                    writer.Write(tag);
                    writer.Write(permissions);
                    writer.Write(id);
                }
            }
            return stream.ToArray();
        }

        /// <summary>
        /// Reads the access control list of a file
        /// </summary>
        /// <param name="path">The path of the file</param>
        /// <returns>The list as text, or an empty string if the file only has a mode</returns>
        private static string ReadAcl(string path)
            => Mono.Unix.Native.Syscall.getxattr(path, ACL_ATTRIBUTE, out var value) > 0 ? Convert.ToHexString(value) : "";

        /// <summary>
        /// A default access control list on the destination folder replaces the umask for new files, and can be
        /// stricter than it. With a named user in the list, the group bits of the mode hold the mask of the list.
        /// </summary>
        [Test]
        [Platform("Linux")]
        [TestCase(true, false, false)]
        [TestCase(false, true, false)]
        [TestCase(true, false, true)]
        [TestCase(false, true, true)]
        public async Task BackupFilesFollowTheDefaultAclOfTheDestination(bool moveForPut, bool disableStreaming, bool namedUser)
        {
            const ushort USER_OBJ = 0x01, USER = 0x02, GROUP_OBJ = 0x04, MASK = 0x10, OTHER = 0x20;
            var acl = namedUser
                // user::rwx, user:54321:rw-, group::---, mask::rw-, other::---
                ? BuildAcl((USER_OBJ, 7, -1), (USER, 6, 54321), (GROUP_OBJ, 0, -1), (MASK, 6, -1), (OTHER, 0, -1))
                // user::rwx, group::r-x, other::---
                : BuildAcl((USER_OBJ, 7, -1), (GROUP_OBJ, 5, -1), (OTHER, 0, -1));
            if (Mono.Unix.Native.Syscall.setxattr(TARGETFOLDER, DEFAULT_ACL_ATTRIBUTE, acl) != 0)
                Assert.Ignore($"The filesystem does not take a default access control list: {Mono.Unix.Native.Syscall.GetLastError()}");

            var tempFolder = Path.Combine(BASEFOLDER, "move-for-put-temp");
            Directory.CreateDirectory(tempFolder);
            try
            {
                // What a file that is written to the destination gets
                var reference = Path.Combine(TARGETFOLDER, "reference");
                File.WriteAllText(reference, "");
                var expectedMode = File.GetUnixFileMode(reference);
                var expectedAcl = ReadAcl(reference);
                File.Delete(reference);
                Assert.IsFalse(expectedMode.HasFlag(UnixFileMode.OtherRead), "The default access control list is not applied to new files");
                Assert.AreEqual(namedUser, expectedAcl != "", "A new file only has an access control list of its own with a named user");

                File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
                var opts = TestOptions.Expand(new { use_move_for_put = moveForPut, disable_streaming_transfers = disableStreaming, tempdir = tempFolder });
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, opts, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

                var files = Directory.GetFiles(TARGETFOLDER);
                Assert.GreaterOrEqual(files.Length, 3, "The backup should have made a dblock, a dindex and a dlist file");

                foreach (var file in files)
                {
                    Assert.AreEqual(expectedMode, File.GetUnixFileMode(file), $"{Path.GetFileName(file)} does not have the mode of a new file in the destination");
                    Assert.AreEqual(expectedAcl, ReadAcl(file), $"{Path.GetFileName(file)} does not have the access control list of a new file in the destination");
                }
            }
            finally
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
            }
        }

        /// <summary>
        /// A new file can get its group from the folder it is made in, and a moved file keeps the group of
        /// the temporary folder. The group bits of the mode of a new file are then for another group.
        /// </summary>
        [Test]
        public async Task MovedFilesGetTheGroupOfANewFile()
        {
            Assert.AreEqual(0, Mono.Unix.Native.Syscall.stat(TARGETFOLDER, out var folder), "The destination folder cannot be examined");

            // Root can give the folder any group, and other users one of their own groups
            var groups = new uint[Math.Max(0, Mono.Unix.Native.Syscall.getgroups(0, Array.Empty<uint>()))];
            Mono.Unix.Native.Syscall.getgroups(groups.Length, groups);
            var other = Mono.Unix.Native.Syscall.geteuid() == 0
                ? (uint?)(folder.st_gid + 54321)
                : groups.Where(x => x != folder.st_gid && x != Mono.Unix.Native.Syscall.getegid()).Select(x => (uint?)x).FirstOrDefault();
            if (other == null || Mono.Unix.Native.Syscall.chown(TARGETFOLDER, unchecked((int)folder.st_uid), unchecked((int)other.Value)) != 0)
                Assert.Ignore("There is no other group to give the destination folder");

            // On Linux a new file only gets the group of the folder with this, and elsewhere it always does
            File.SetUnixFileMode(TARGETFOLDER, File.GetUnixFileMode(TARGETFOLDER) | UnixFileMode.SetGroup | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

            var tempFolder = Path.Combine(BASEFOLDER, "move-for-put-temp");
            Directory.CreateDirectory(tempFolder);
            try
            {
                var reference = Path.Combine(TARGETFOLDER, "reference");
                File.WriteAllText(reference, "");
                Assert.AreEqual(0, Mono.Unix.Native.Syscall.stat(reference, out var expected), "The new file cannot be examined");
                File.Delete(reference);
                Assert.AreEqual(other.Value, expected.st_gid, "A new file does not get the group of the destination folder");

                File.WriteAllText(Path.Combine(DATAFOLDER, "a.txt"), "some data");
                var opts = TestOptions.Expand(new { use_move_for_put = true, tempdir = tempFolder });
                using (var c = new Library.Main.Controller("file://" + TARGETFOLDER, opts, null))
                    TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER]));

                var files = Directory.GetFiles(TARGETFOLDER);
                Assert.GreaterOrEqual(files.Length, 3, "The backup should have made a dblock, a dindex and a dlist file");

                foreach (var file in files)
                {
                    Assert.AreEqual(0, Mono.Unix.Native.Syscall.stat(file, out var actual), $"{Path.GetFileName(file)} cannot be examined");
                    Assert.AreEqual(expected.st_gid, actual.st_gid, $"{Path.GetFileName(file)} does not have the group of a new file in the destination");
                    Assert.AreEqual(expected.st_mode, actual.st_mode, $"{Path.GetFileName(file)} does not have the mode of a new file in the destination");
                }
            }
            finally
            {
                if (Directory.Exists(tempFolder))
                    Directory.Delete(tempFolder, true);
            }
        }

        /// <summary>
        /// A download that replaces the local file with a link removes the file first. When the link cannot
        /// be made, the data is copied to a file that is no longer there, which must not be made for everyone.
        /// </summary>
        [Test]
        public async Task DownloadToAMissingFileIsForTheOwnerOnly()
        {
            var stored = Path.Combine(TARGETFOLDER, "stored.bin");
            File.WriteAllText(stored, "some data");
            File.SetUnixFileMode(stored, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            var local = Path.Combine(BASEFOLDER, "downloaded.bin");
            File.Delete(local);
            try
            {
                using (var backend = new Library.Backend.File("file://" + TARGETFOLDER, new Dictionary<string, string?>()))
                    await backend.GetAsync("stored.bin", local, CancellationToken.None);

                Assert.AreEqual("some data", File.ReadAllText(local));
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(local), "The downloaded file can be read by others");
            }
            finally
            {
                File.Delete(local);
            }
        }

        /// <summary>
        /// A download that is not streamed copies the stored file over a temporary file that only the current
        /// user can read. A file copy gives the target the mode of the source, which opened the temporary file
        /// to everyone that can read the stored file.
        /// </summary>
        [Test]
        public async Task DownloadKeepsTheModeOfTheLocalFile()
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            var stored = Path.Combine(TARGETFOLDER, "stored.bin");
            File.WriteAllText(stored, "some data");
            File.SetUnixFileMode(stored, ownerOnly | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            using var local = new Library.Utility.TempFile();
            File.WriteAllText(local, "data from an earlier use that is longer than the stored file");
            Assert.AreEqual(ownerOnly, File.GetUnixFileMode(local), "A temporary file should only be readable by its owner");

            using (var backend = new Library.Backend.File("file://" + TARGETFOLDER, new Dictionary<string, string?>()))
                await backend.GetAsync("stored.bin", (string)local, CancellationToken.None);

            Assert.AreEqual("some data", File.ReadAllText(local));
            Assert.AreEqual(ownerOnly, File.GetUnixFileMode(local), "The downloaded file can be read by others");
        }
    }
}
