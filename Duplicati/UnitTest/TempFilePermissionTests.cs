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

using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Duplicati.Library.Utility;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Temporary files and folders hold unencrypted backup data in a folder that is
    /// usually shared with other users, so only the owner may have access to them.
    /// </summary>
    [Platform(Exclude = "Win")]
    [UnsupportedOSPlatform("windows")]
    public class TempFilePermissionTests
    {
        private const UnixFileMode OwnerOnlyFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        private const UnixFileMode OwnerOnlyFolder = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;

        [Test]
        [Category("Utility")]
        public void TempFileIsOwnerOnly()
        {
            using var tf = new TempFile();
            Assert.AreEqual(OwnerOnlyFile, File.GetUnixFileMode(tf));
        }

        [Test]
        [Category("Utility")]
        public void TempFileWithPrefixIsOwnerOnly()
        {
            using var tf = TempFile.CreateWithPrefix("prefix-");
            Assert.AreEqual(OwnerOnlyFile, File.GetUnixFileMode(tf));
        }

        [Test]
        [Category("Utility")]
        public void TempFileInFolderIsOwnerOnly()
        {
            using var folder = new TempFolder();
            using var tf = TempFile.CreateInFolder(folder, false);
            Assert.AreEqual(OwnerOnlyFile, File.GetUnixFileMode(tf));
        }

        [Test]
        [Category("Utility")]
        public void TempFileStaysOwnerOnlyWhenRewritten()
        {
            // Volume writers open the existing temporary file for writing, which truncates it
            using var tf = new TempFile();
            using (var fs = File.Create(tf))
                fs.WriteByte(1);
            File.WriteAllText(tf, "data");

            Assert.AreEqual(OwnerOnlyFile, File.GetUnixFileMode(tf));
        }

        [Test]
        [Category("Utility")]
        public void WrappedExistingFileKeepsPermissions()
        {
            using var folder = new TempFolder();
            var path = Path.Combine(folder, "existing");
            File.WriteAllText(path, "data");
            var mode = OwnerOnlyFile | UnixFileMode.GroupRead | UnixFileMode.OtherRead;
            File.SetUnixFileMode(path, mode);

            using var tf = TempFile.WrapExistingFile(path);
            Assert.AreEqual(mode, File.GetUnixFileMode(path));
            Assert.AreEqual("data", File.ReadAllText(path));
        }

        [Test]
        [Category("Utility")]
        public void TempFolderIsOwnerOnly()
        {
            using var folder = new TempFolder();
            Assert.AreEqual(OwnerOnlyFolder, File.GetUnixFileMode(folder));
        }
    }

    /// <summary>
    /// On Windows a temporary file or folder would inherit the permissions of the folder it
    /// is placed in, so it gets explicit permissions for the current user, SYSTEM and Administrators.
    /// </summary>
    [Platform(Include = "Win")]
    [SupportedOSPlatform("windows")]
    public class TempFileWindowsPermissionTests
    {
        /// <summary>
        /// Asserts that the permissions are not inherited and only cover the expected accounts
        /// </summary>
        /// <param name="security">The permissions to check</param>
        private static void AssertOwnerOnly(FileSystemSecurity security)
        {
            var expected = new HashSet<SecurityIdentifier>
            {
                WindowsIdentity.GetCurrent().User!, // A signed-in Windows user always has a SID
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)
            };

            Assert.IsTrue(security.AreAccessRulesProtected, "The permissions must not be inherited");

            var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().ToList();
            Assert.IsNotEmpty(rules);
            foreach (var rule in rules)
            {
                Assert.AreEqual(AccessControlType.Allow, rule.AccessControlType);
                Assert.IsTrue(expected.Contains((SecurityIdentifier)rule.IdentityReference), $"Unexpected access for {rule.IdentityReference}");
            }
        }

        /// <summary>
        /// Creates a folder that grants all users access to the folder and what is created in it
        /// </summary>
        /// <returns>The folder, which the caller must dispose</returns>
        private static TempFolder CreateSharedFolder()
        {
            var folder = new TempFolder();
            var info = new DirectoryInfo(folder);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null),
                FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            info.SetAccessControl(security);
            return folder;
        }

        [Test]
        [Category("Utility")]
        public void TempFileIsOwnerOnly()
        {
            using var tf = new TempFile();
            AssertOwnerOnly(new FileInfo(tf).GetAccessControl());
        }

        [Test]
        [Category("Utility")]
        public void TempFileInSharedFolderIsOwnerOnly()
        {
            using var folder = CreateSharedFolder();
            using var tf = TempFile.CreateInFolder(folder, false);
            AssertOwnerOnly(new FileInfo(tf).GetAccessControl());
        }

        [Test]
        [Category("Utility")]
        public void TempFileStaysOwnerOnlyWhenRewritten()
        {
            using var folder = CreateSharedFolder();
            using var tf = TempFile.CreateInFolder(folder, false);
            using (var fs = File.Create(tf))
                fs.WriteByte(1);
            File.WriteAllText(tf, "data");

            AssertOwnerOnly(new FileInfo(tf).GetAccessControl());
        }

        [Test]
        [Category("Utility")]
        public void TempFolderIsOwnerOnly()
        {
            using var folder = new TempFolder();
            AssertOwnerOnly(new DirectoryInfo(folder).GetAccessControl());
        }

        [Test]
        [Category("Utility")]
        public void TempFolderInSharedFolderIsOwnerOnly()
        {
            using var parent = CreateSharedFolder();
            using var folder = new TempFolder(Path.Combine(parent, "child"));
            AssertOwnerOnly(new DirectoryInfo(folder).GetAccessControl());
        }

        [Test]
        [Category("Utility")]
        public void ExistingFolderKeepsPermissions()
        {
            using var parent = CreateSharedFolder();
            var before = new DirectoryInfo(parent).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);

            var wrapped = new TempFolder((string)parent) { Protected = true };
            wrapped.Dispose();

            Assert.AreEqual(before, new DirectoryInfo(parent).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        }
    }
}
