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
using Duplicati.Library.Common.IO;

namespace Duplicati.Library.Utility
{
    /// <summary>
    /// This represents a temporary folder, that will be automatically removed when disposed
    /// </summary>
    public class TempFolder : IDisposable
    {
        private string m_folder;
        private bool m_protect;

        public TempFolder()
            : this(System.IO.Path.Combine(SystemTempPath, Guid.NewGuid().ToString()))
        {
        }

        public TempFolder(string folder)
        {
            m_protect = false;
            m_folder = Util.AppendDirSeparator(folder);

            // Make a private temp folder, a folder that already exists keeps its permissions
            if (!OperatingSystem.IsWindows())
                System.IO.Directory.CreateDirectory(m_folder, System.IO.UnixFileMode.UserRead | System.IO.UnixFileMode.UserWrite | System.IO.UnixFileMode.UserExecute);
            else if (!System.IO.Directory.Exists(m_folder))
            {
                System.IO.Directory.CreateDirectory(m_folder);
                TempFile.TrySetWindowsPermissions(m_folder, () => SystemIO.IO_OS.DirectorySetPermissionUserRWOnly(new PathString(m_folder), false));
            }
        }

        /// <summary>
        /// Creates a folder in the temporary folder that only the current user can access, and that
        /// is kept until it is deleted or <see cref="TempFile.RemoveOldApplicationTempFiles"/>
        /// finds it old. It is for files that are made later, under a name that is known before
        /// they exist. Such a name in the temporary folder itself can be taken by another user,
        /// who can put a link in its place. Inside this folder it cannot.
        /// </summary>
        /// <returns>The path of the new folder</returns>
        public static string CreateApplicationFolder()
        {
            var path = System.IO.Path.Combine(SystemTempPath, TempFile.APPLICATION_PREFIX + Guid.NewGuid().ToString());

            // Creating a folder that is there already is not an error, and such a folder, or a
            // link to one, could belong to someone else
            if (System.IO.Directory.Exists(path) || System.IO.File.Exists(path))
                throw new System.IO.IOException($"The temporary folder \"{path}\" already exists");

            using (new TempFolder(path) { Protected = true }) { }
            if (new System.IO.DirectoryInfo(path).LinkTarget != null)
                throw new System.IO.IOException($"The temporary folder \"{path}\" was replaced by a link");

            return path;
        }

        /// <summary>
        /// Whether a path is a folder made by <see cref="CreateApplicationFolder"/>
        /// </summary>
        /// <param name="path">The path to check</param>
        /// <returns><c>true</c> if the path is directly in the temporary folder, has the name of such a folder, and is a folder that only the current user can access</returns>
        public static bool IsApplicationFolder(string path)
        {
            var full = System.IO.Path.GetFullPath(path).TrimEnd(System.IO.Path.DirectorySeparatorChar);
            var parent = System.IO.Path.GetDirectoryName(full);
            var name = System.IO.Path.GetFileName(full);

            // Anyone can make a folder with such a name in a shared temporary folder. One that others
            // have no access to cannot be changed by them, nor replaced where only the owner of an entry
            // can remove it, as in /tmp, so what is found in it was put there by this user.
            return parent != null
                && string.Equals(parent.TrimEnd(System.IO.Path.DirectorySeparatorChar), System.IO.Path.GetFullPath(SystemTempPath).TrimEnd(System.IO.Path.DirectorySeparatorChar), Utility.ClientFilenameStringComparison)
                && name.StartsWith(TempFile.APPLICATION_PREFIX, StringComparison.Ordinal)
                && Guid.TryParseExact(name.Substring(TempFile.APPLICATION_PREFIX.Length), "D", out _)
                && System.IO.Directory.Exists(full)
                && SystemIO.IO_OS.DirectoryHasPermissionUserRWOnly(new PathString(full), false, out _);
        }

        /// <summary>
        /// Deletes a folder made by <see cref="CreateApplicationFolder"/> and the files in it.
        /// Any other folder is left alone.
        /// </summary>
        /// <param name="path">The path of the folder</param>
        /// <returns><c>true</c> if the folder was deleted</returns>
        public static bool DeleteApplicationFolder(string path)
        {
            if (!IsApplicationFolder(path))
                return false;

            // No folders are made in it, so one with a folder in it is not emptied
            foreach (var file in System.IO.Directory.GetFiles(path))
                System.IO.File.Delete(file);
            System.IO.Directory.Delete(path, false);
            return true;
        }

        /// <summary>
        /// A value indicating if the folder is protected, meaning that it will not be deleted when the instance is disposed.
        /// Defaults to false, meaning that the folder will be deleted when disposed.
        /// </summary>
        public bool Protected
        {
            get { return m_protect; }
            set { m_protect = value; }
        }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(folder))]
        public static implicit operator string?(TempFolder? folder)
        {
            return folder == null ? null : folder.m_folder;
        }

        #region IDisposable Members

        public void Dispose()
        {
            try
            {
                if (!m_protect && m_folder != null && System.IO.Directory.Exists(m_folder))
                    System.IO.Directory.Delete(m_folder, true);
                // Cleared on dispose; a disposed folder is not used
                m_folder = null!;
            }
            catch
            {
            }
        }

        #endregion

        /// <summary>
        /// Gets or sets the global temporary path used to store temporary files.
        /// Set to null to use the system default.
        /// </summary>
        public static string SystemTempPath
        {
            get
            {
                return SystemContextSettings.Tempdir;
            }
            set
            {
                if (!System.IO.Directory.Exists(value))
                    throw new Exception(Strings.TempFolder.TempFolderDoesNotExistError(value));
                SystemContextSettings.Tempdir = value;
            }
        }
    }
}