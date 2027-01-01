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
using System.Text;
using Duplicati.Library.Interface;
using System.IO;

namespace Duplicati.Library.Main.Volumes
{
    public class BlockVolumeReader : VolumeReaderBase
    {
        public BlockVolumeReader(ICompression compression, Options options)
            : base(compression, options)
        {
        }

        /// <summary>
        /// Creates a reader for a block volume that is already open.
        /// </summary>
        /// <param name="compression">The archive to read.</param>
        /// <param name="options">The options.</param>
        /// <param name="disposeCompression">True if the reader takes ownership of the archive and disposes it.</param>
        public BlockVolumeReader(ICompression compression, Options options, bool disposeCompression)
            : base(compression, options, disposeCompression)
        {
        }

        public BlockVolumeReader(string compressor, string file, Options options, string? remoteName = null)
            : base(compressor, file, options, remoteName)
        {
        }

        public int ReadBlock(string hash, byte[] blockbuffer)
        {
            // A volume that does not hold the block gives no stream, which happens when the database places the block in the wrong volume
            using (var fs = m_compression.OpenRead(Library.Utility.Utility.Base64PlainToBase64Url(hash))
                ?? throw new InvalidDataException(string.Format("The block {0} is not in the block volume", hash)))
                return Library.Utility.Utility.ForceStreamRead(fs, blockbuffer, blockbuffer.Length);
        }

        /// <summary>
        /// Returns how a block was stored, so it can be written into another volume the same way
        /// </summary>
        /// <param name="hash">The hash of the block</param>
        /// <returns>The compression hint of the stored block</returns>
        public CompressionHint GetCompressionHint(string hash)
            => m_compression.GetCompressionHint(Library.Utility.Utility.Base64PlainToBase64Url(hash));

        public IEnumerable<string> ReadBlocklist(string hash, long hashsize)
        {
            return ReadBlocklistUnverified(m_compression, Library.Utility.Utility.Base64PlainToBase64Url(hash), hashsize);
        }

        /// <summary>
        /// Opens the blocklist with the given hash without checking its contents
        /// </summary>
        /// <param name="hash">The hash of the blocklist</param>
        /// <returns>The stream with the blocklist, or null if the volume does not hold it, which callers handle as a damaged volume</returns>
        public Stream? ReadBlocklistRaw(string hash)
        {
            return m_compression.OpenRead(Library.Utility.Utility.Base64PlainToBase64Url(hash));
        }

        //Filenames are encoded with "modified Base64 for URL" https://en.wikipedia.org/wiki/Base64#URL_applications, 
        // to prevent clashes with filename paths where forward slash has special meaning
        private readonly System.Text.RegularExpressions.Regex m_base64_urlsafe_detector = new System.Text.RegularExpressions.Regex("[a-zA-Z0-9-_]+={0,2}");
        public IEnumerable<KeyValuePair<string, long>> Blocks
        {
            get
            {
                return
                    from n in m_compression.ListFilesWithSize(null)
                    let valid = m_base64_urlsafe_detector.Match(n.Key)
                    where valid.Success && valid.Length == n.Key.Length && n.Key.Length % 4 == 0 && n.Key != MANIFEST_FILENAME
                    select new KeyValuePair<string, long>(Library.Utility.Utility.Base64UrlToBase64Plain(n.Key), n.Value);
            }
        }
    }
}
