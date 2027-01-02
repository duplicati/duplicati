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
using System.Linq;
using Duplicati.Library.Common.IO;

namespace Duplicati.Library.Utility
{
    /// <summary>
    /// This class represents a temporary file that will be automatically deleted when disposed
    /// </summary>
    public class TempFile : IDisposable
    {
        /// <summary>
        /// The prefix applied to all temporary files
        /// </summary>
        public static string APPLICATION_PREFIX = Utility.getEntryAssembly().FullName!.Substring(0, 3).ToLower(System.Globalization.CultureInfo.InvariantCulture) + "-";

        private string m_path;
        private bool m_protect;
        private bool m_disposed = false;

#if DEBUG
        //In debug mode, we track the creation of temporary files, and encode the generating method into the name
        private static readonly object m_lock = new object();
        private static readonly Dictionary<string, System.Diagnostics.StackTrace> m_fileTrace = new Dictionary<string, System.Diagnostics.StackTrace>();

        // Process-wide monotonic counter appended to each generated name to guarantee
        // uniqueness. The timestamp is only second-precision and the Guid is truncated to
        // 8 characters, so under load (many temp files created in the same second by the
        // same caller) those alone can collide, which would produce duplicate file paths
        // and throw from the m_fileTrace.Add below.
        private static long m_uniqueCounter;

        public static System.Diagnostics.StackTrace? GetStackTraceForTempFile(string filename)
        {
            lock (m_lock)
                if (m_fileTrace.ContainsKey(filename))
                    return m_fileTrace[filename];
                else
                    return null;
        }

        internal static string GenerateUniqueName()
        {
            // The trailing sequence number guarantees a unique name even when the caller,
            // second-precision timestamp, and truncated Guid all coincide.
            var seq = System.Threading.Interlocked.Increment(ref m_uniqueCounter);
            var st = new System.Diagnostics.StackTrace();
            foreach (var f in st.GetFrames())
            {
                var method = f.GetMethod();
                if (method?.DeclaringType is { } type && type.Assembly != typeof(TempFile).Assembly)
                {
                    var n = string.Format("{0}_{1}_{2}_{3}_{4}", type.FullName, method.Name, Library.Utility.Utility.SerializeDateTime(DateTime.UtcNow), Guid.NewGuid().ToString().Substring(0, 8), seq);
                    if (n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0)
                        n = string.Format("{0}_{1}_{2}_{3}_{4}", type.Name, method.Name, Library.Utility.Utility.SerializeDateTime(DateTime.UtcNow), Guid.NewGuid().ToString().Substring(0, 8), seq);
                    if (n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) < 0)
                    {
                        lock (m_lock)
                            m_fileTrace.Add(n, st);
                        return n;
                    }
                }
            }

            var s = string.Format("{0}_{1}", Guid.NewGuid(), seq);
            lock (m_lock)
                m_fileTrace.Add(s, st);
            return s;
        }
#else
        internal static string GenerateUniqueName()
        {
            return APPLICATION_PREFIX + Guid.NewGuid().ToString();
        }
#endif
        /// <summary>
        /// The name of the temp file
        /// </summary>
        public string Name => m_path;

        /// <summary>
        /// Gets all temporary files found in the current tempdir, that matches the application prefix
        /// </summary>
        /// <returns>The application temp files.</returns>
        private static IEnumerable<string> GetApplicationTempFiles()
        {
#if DEBUG
            return SystemIO.IO_OS.GetFiles(new PathString(TempFolder.SystemTempPath), "Duplicati*");
#else
            return SystemIO.IO_OS.GetFiles(new PathString(TempFolder.SystemTempPath), APPLICATION_PREFIX + "*");
#endif
        }

        /// <summary>
        /// Removes all old temporary files for this application.
        /// </summary>
        /// <param name="errorcallback">An optional callback method for logging errors</param>
        public static void RemoveOldApplicationTempFiles(Action<string, Exception>? errorcallback = null)
        {
#if DEBUG
            var expires = TimeSpan.FromHours(3);
#else
            var expires = TimeSpan.FromDays(30);
#endif
            foreach (string e in GetApplicationTempFiles())
            {
                try
                {
                    if (DateTime.UtcNow > (System.IO.File.GetLastWriteTimeUtc(e) + expires))
                    {
                        System.IO.File.Delete(e);
                    }
                }
                catch (Exception ex)
                {
                    errorcallback?.Invoke(e, ex);
                }
            }

            // The folders made by TempFolder.CreateApplicationFolder, which are as old as the newest file in them
            foreach (var e in System.IO.Directory.GetDirectories(TempFolder.SystemTempPath, APPLICATION_PREFIX + "*"))
            {
                try
                {
                    if (!TempFolder.IsApplicationFolder(e))
                        continue;

                    var newest = System.IO.Directory.GetFiles(e).Select(System.IO.File.GetLastWriteTimeUtc)
                        .Append(System.IO.Directory.GetLastWriteTimeUtc(e)).Max();
                    if (DateTime.UtcNow > newest + expires)
                        TempFolder.DeleteApplicationFolder(e);
                }
                catch (Exception ex)
                {
                    errorcallback?.Invoke(e, ex);
                }
            }
        }

        public TempFile()
            : this(System.IO.Path.Combine(TempFolder.SystemTempPath, GenerateUniqueName()))
        {
        }

        private TempFile(string path)
        {
            m_path = path;
            m_protect = false;
            if (!System.IO.File.Exists(m_path))
                CreateOwnerOnlyFile(m_path);
        }

        /// <summary>
        /// Creates an empty file that only the current user can access.
        /// Code that later opens the file for writing truncates it, which keeps the permissions.
        /// </summary>
        /// <param name="path">The path of the file to create</param>
        private static void CreateOwnerOnlyFile(string path)
        {
            // The file must be created here, so a file that another user manages to place
            // at the path after the check above is refused instead of being reused
            using (SystemIO.IO_OS.FileOpenReadWriteOwnerOnly(new PathString(path), true, out var limitError))
            {
                // Elsewhere the mode is given when the file is created, and a filesystem without
                // permissions is not reported, as before
                if (limitError != null && OperatingSystem.IsWindows())
                    LogPermissionsNotSet(path, limitError);
            }
        }

        /// <summary>
        /// Flag that keeps the warning about permissions that cannot be set to one per process
        /// </summary>
        private static int m_permissionWarningLogged;

        /// <summary>
        /// Applies owner-only permissions to a temporary file or folder on Windows.
        /// The temporary folder can be on a filesystem without permissions, such as FAT on a RAM disk,
        /// and that must not prevent the operation, so a failure is logged and otherwise ignored.
        /// </summary>
        /// <param name="path">The path the permissions are applied to</param>
        /// <param name="apply">The method that applies the permissions</param>
        internal static void TrySetWindowsPermissions(string path, Action apply)
        {
            try
            {
                apply();
            }
            catch (Exception ex)
            {
                LogPermissionsNotSet(path, ex);
            }
        }

        /// <summary>
        /// Logs that a temporary file or folder could not be limited to the current user, once per process
        /// </summary>
        /// <param name="path">The path of the file or folder</param>
        /// <param name="ex">The error that prevented it</param>
        private static void LogPermissionsNotSet(string path, Exception ex)
        {
            if (System.Threading.Interlocked.Exchange(ref m_permissionWarningLogged, 1) == 0)
                Logging.Log.WriteWarningMessage("TempFile", "TempPermissionsNotSet", ex, "Failed to restrict access to the temporary item \"{0}\", other users may be able to read temporary files: {1}", path, ex.Message);
        }

        /// <summary>
        /// A value indicating if the file is protected, meaning that it will not be deleted when the instance is disposed.
        /// Defaults to false, meaning that the file will be deleted when disposed.
        /// </summary>
        public bool Protected
        {
            get { return m_protect; }
            set { m_protect = value; }
        }

        [return: System.Diagnostics.CodeAnalysis.NotNullIfNotNull(nameof(path))]
        public static implicit operator string?(TempFile? path)
        {
            return path == null ? null : path.m_path;
        }

        /// <summary>
        /// Converts the temporary file to the path it uses, for the file system calls.
        /// The path is made by Duplicati, so it does not need any other handling.
        /// </summary>
        /// <param name="path">The temporary file.</param>
        /// <returns>The path of the temporary file.</returns>
        public static implicit operator PathString(TempFile path)
        {
            return new PathString(path?.m_path!);
        }

        public static implicit operator TempFile(string path)
        {
            return new TempFile(path);
        }

        public static TempFile WrapExistingFile(string path)
        {
            return new TempFile(path);
        }

        public static TempFile CreateInFolder(string path, bool autocreatefolder)
        {
            if (autocreatefolder && !System.IO.Directory.Exists(path))
                System.IO.Directory.CreateDirectory(path);

            return new TempFile(System.IO.Path.Combine(path, GenerateUniqueName()));
        }

        public static TempFile CreateWithPrefix(string prefix)
        {
            return new TempFile(System.IO.Path.Combine(TempFolder.SystemTempPath, prefix + GenerateUniqueName()));
        }

        protected void Dispose(bool disposing)
        {
            m_disposed = true;

            if (disposing)
                GC.SuppressFinalize(this);

            try
            {
                if (!m_protect && m_path != null && System.IO.File.Exists(m_path))
                    System.IO.File.Delete(m_path);
                // Cleared on dispose; a disposed file is not used
                m_path = null!;
            }
            catch
            {
            }
        }

        #region IDisposable Members

        public void Dispose()
        {
            Dispose(true);
        }

        #endregion

        ~TempFile()
        {
            if (!m_disposed)
                Logging.Log.WriteWarningMessage("TempFile", "Finalizer", null, "TempFile was not disposed, cleaning up");

            Dispose(false);
        }

        /// <summary>
        /// Swaps two instances of temporary files, equivalent to renaming the files but requires no IO
        /// </summary>
        /// <param name="tf">The temp file to swap with</param>
        public void Swap(TempFile tf)
        {
            string p = m_path;
            m_path = tf.m_path;
            tf.m_path = p;
        }
    }
}
