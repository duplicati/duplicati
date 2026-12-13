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
using System.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Operation.Common;

namespace Duplicati.Library.Main.Volumes
{
    public abstract class VolumeWriterBase : VolumeBase, IDisposable
    {
        // Cleared by Close and Dispose; the volume is not written after that
        protected ICompression m_compression;
        // Cleared on dispose; a disposed volume is not used
        protected Library.Utility.TempFile m_localfile;
        // Cleared by Close and Dispose; the volume is not written after that
        protected Stream m_localFileStream;
        // Set by ResetRemoteFilename; cleared on dispose, and a disposed volume is not used
        protected string m_volumename = null!;
        public string LocalFilename { get { return m_localfile; } }
        public string RemoteFilename { get { return m_volumename; } }
        public Library.Utility.TempFile TempFile { get { return m_localfile; } }

        /// <summary>
        /// True if the local file is encrypted while it is written, so it is ready to be uploaded
        /// </summary>
        public bool IsEncrypted { get; private set; }

        public abstract RemoteVolumeType FileType { get; }

        public long VolumeID { get; set; }

        public void SetRemoteFilename(string name)
        {
            m_volumename = name;
        }

        protected VolumeWriterBase(Options options)
            : this(options, DateTime.UtcNow)
        {
        }

        public static string GenerateGuid()
        {
            var s = Guid.NewGuid().ToString("N");

            //We can choose shorter GUIDs here

            return s;

        }

        public void ResetRemoteFilename(Options options, DateTime timestamp)
        {
            m_volumename = GenerateFilename(this.FileType, options.Prefix, GenerateGuid(), timestamp, options.CompressionModule, options.NoEncryption ? null : options.EncryptionModule);
        }

        protected VolumeWriterBase(Options options, DateTime timestamp)
            : this(options, timestamp, false)
        {
        }

        /// <summary>
        /// Creates a volume
        /// </summary>
        /// <param name="options">The options</param>
        /// <param name="timestamp">The time in the name of the volume</param>
        /// <param name="rawFileNames"><c>true</c> if the paths in the volume are written as in <see cref="Library.Common.IO.RawFileName"/>, which the manifest then says</param>
        /// <param name="encryptWhileWriting"><c>true</c> to encrypt the volume while it is written, where possible, see <see cref="IsEncrypted"/></param>
        protected VolumeWriterBase(Options options, DateTime timestamp, bool rawFileNames, bool encryptWhileWriting = false)
            : base(options)
        {
            if (!string.IsNullOrWhiteSpace(options.AsynchronousUploadFolder))
                m_localfile = Library.Utility.TempFile.CreateInFolder(options.AsynchronousUploadFolder, true);
            else
                m_localfile = new Library.Utility.TempFile();

            ResetRemoteFilename(options, timestamp);

            m_localFileStream = new System.IO.FileStream(m_localfile, FileMode.Create, FileAccess.Write, FileShare.Read);
            if (encryptWhileWriting && CanEncryptWhileWriting(options))
            {
                m_localFileStream = CreateEncryptingStream(options, m_localFileStream);
                IsEncrypted = true;
            }

            m_compression = DynamicLoader.CompressionLoader.GetModule(options.CompressionModule, m_localFileStream, ArchiveMode.Write, options.RawOptions)
                ?? throw new InvalidOperationException($"Unsupported compression module: {options.CompressionModule}");

            if (m_compression == null)
                throw new UserInformationException(string.Format("Unsupported compression module: {0}", options.CompressionModule), "UnsupportedCompressionModule");

            AddManifestFile(rawFileNames);
        }

        /// <summary>
        /// Checks if a volume can be encrypted while it is written. GPG is a separate program that would run for as long
        /// as the volume is filled, so only the built-in encryption is used this way. A dry run uploads nothing.
        /// </summary>
        /// <param name="options">The options</param>
        /// <returns><c>true</c> if the volume can be encrypted while it is written</returns>
        private static bool CanEncryptWhileWriting(Options options)
            => !options.NoEncryption && !options.Dryrun && options.EncryptionModule == "aes";

        /// <summary>
        /// Creates a stream that encrypts what is written to the file
        /// </summary>
        /// <param name="options">The options</param>
        /// <param name="file">The file to write to</param>
        /// <returns>The stream to write the archive to</returns>
        private static EntryBufferStream CreateEncryptingStream(Options options, Stream file)
        {
            try
            {
                using var encryption = DynamicLoader.EncryptionLoader.GetModule(options.EncryptionModule, options.Passphrase, options.RawOptions)
                    ?? throw new Exception(Strings.BackendMananger.EncryptionModuleNotFound(options.EncryptionModule));
                return new EntryBufferStream(encryption.Encrypt(file));
            }
            catch
            {
                file.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Encrypts and writes the files added so far. Must not be called while a file is being added.
        /// </summary>
        protected void CommitEntries()
            => (m_localFileStream as EntryBufferStream)?.Commit();

        protected void AddManifestFile(bool rawFileNames)
        {
            using (var sr = new StreamWriter(m_compression.CreateFile(MANIFEST_FILENAME, CompressionHint.Compressible, DateTime.UtcNow), ENCODING))
                sr.Write(ManifestData.GetManifestInstance(m_blocksize, m_blockhash, m_filehash, rawFileNames));
        }

        public virtual void Dispose()
        {
            if (m_compression != null)
                try { m_compression.Dispose(); }
                finally { m_compression = null!; }

            if (m_localFileStream != null)
                try { m_localFileStream.Dispose(); }
                finally { m_localFileStream = null!; }

            if (m_localfile != null)
            {
                m_localfile.Protected = false;
                try { m_localfile.Dispose(); }
                finally { m_localfile = null!; }
            }

            m_volumename = null!;
        }

        public virtual void Close()
        {
            if (m_compression != null)
                try { m_compression.Dispose(); }
                finally { m_compression = null!; }

            if (m_localFileStream != null)
                try { m_localFileStream.Dispose(); }
                finally { m_localFileStream = null!; }
        }

        public long Filesize { get { return m_compression.Size + m_compression.FlushBufferSize; } }

    }
}
