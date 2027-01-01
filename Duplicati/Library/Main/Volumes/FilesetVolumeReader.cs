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
using Newtonsoft.Json;
using System.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Common.IO;

namespace Duplicati.Library.Main.Volumes
{
    public class FilesetVolumeReader : VolumeReaderBase
    {
        /// <summary>
        /// The tag used for logging
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<FilesetVolumeReader>();

        private class FileEntryEnumerable : IEnumerable<IFileEntry>
        {
            private class FileEntryEnumerator : IEnumerator<IFileEntry>
            {
                private class FileEntry : IFileEntry
                {
                    private class BlocklistHashEnumerable : IEnumerable<string>
                    {
                        private class BlocklistHashEnumerator : IEnumerator<string>
                        {
                            private readonly JsonReader m_reader;
                            private string? m_current;
                            private bool m_firstReset = true;
                            private bool m_done = false;
                            public BlocklistHashEnumerator(JsonReader reader)
                            {
                                m_reader = reader;
                            }


                            // Read only after MoveNext returned true
                            public string Current
                            {
                                get { return m_current!; }
                            }

                            public void Dispose()
                            {
                            }

                            object System.Collections.IEnumerator.Current
                            {
                                get { return this.Current; }
                            }

                            public bool MoveNext()
                            {
                                m_firstReset = false;
                                if (m_reader == null || m_done)
                                    return false;

                                if (!m_reader.Read())
                                    throw new InvalidDataException("Got EOF while reading blocklist hashes");

                                if (m_reader.TokenType == JsonToken.EndArray)
                                {
                                    m_done = true;
                                    return false;
                                }

                                if (m_reader.TokenType != JsonToken.String)
                                    throw new InvalidDataException(string.Format("Invalid JSON, expected String, but found {0}, {1}", m_reader.TokenType, m_reader.Value));

                                m_current = m_reader.Value == null ? null : m_reader.Value.ToString();
                                return true;
                            }

                            public void Reset()
                            {
                                if (!m_firstReset)
                                    throw new NotImplementedException();
                            }
                        }

                        private readonly JsonReader m_reader;
                        public BlocklistHashEnumerable(JsonReader reader)
                        {
                            m_reader = reader;
                        }

                        public IEnumerator<string> GetEnumerator()
                        {
                            return new BlocklistHashEnumerator(m_reader);
                        }

                        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
                        {
                            return this.GetEnumerator();
                        }
                    }

                    public FilelistEntryType Type { get; private set; }
                    public string TypeString { get; private set; }
                    // Not set for an entry of an unknown type, which the callers do not expect
                    public string Path { get; private set; } = null!;
                    public string? Hash { get; private set; }
                    public long Size { get; private set; }
                    public DateTime Time { get; private set; }
                    public string? Metahash { get; private set; }
                    public string? Metablockhash { get; private set; }
                    public long Metasize { get; private set; }
                    public string? Blockhash { get; private set; }
                    public long Blocksize { get; private set; }
                    public IEnumerable<string>? BlocklistHashes { get; private set; }
                    public IEnumerable<string>? MetaBlocklistHashes { get; private set; }
                    private readonly JsonReader m_reader;

                    public FileEntry(JsonReader reader, bool legacyNames)
                    {
                        m_reader = reader;
                        this.TypeString = ReadJsonStringProperty(m_reader, "type");

                        FilelistEntryType et;
                        if (!Enum.TryParse<FilelistEntryType>(this.TypeString, true, out et))
                            et = FilelistEntryType.Unknown;
                        this.Type = et;

                        if (this.Type == FilelistEntryType.Unknown)
                        {
                            //Skip this entry by finding the EndObject that matches the StartObject
                            long balance = 1;
                            // The path is only read to name the entry in the log, so it may be missing
                            var isPathValue = false;
                            while (balance > 0 && m_reader.Read())
                            {
                                if (m_reader.TokenType == JsonToken.StartObject)
                                    balance++;
                                else if (m_reader.TokenType == JsonToken.EndObject)
                                    balance--;
                                else if (isPathValue && m_reader.TokenType == JsonToken.String)
                                    this.Path = m_reader.Value?.ToString() ?? string.Empty;

                                isPathValue = balance == 1 && m_reader.TokenType == JsonToken.PropertyName && m_reader.Value?.ToString() == "path";
                            }

                            if (balance != 0)
                                throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry of type {0}", this.TypeString));
                        }
                        else
                        {

                            this.Path = ReadJsonStringProperty(m_reader, "path");
                            if (legacyNames)
                                this.Path = RawFileName.FromLegacy(this.Path);

                            if (this.Type == FilelistEntryType.File || this.Type == FilelistEntryType.AlternateStream)
                            {
                                this.Hash = ReadJsonStringProperty(m_reader, "hash");
                                this.Size = ReadJsonInt64Property(m_reader, "size");
                                this.Time = ReadJsonDateTimeProperty(m_reader, "time");
                            }

                            if (!m_reader.Read())
                                throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));
                            if (m_reader.TokenType == JsonToken.PropertyName && m_reader.Value != null && m_reader.Value.ToString() == "metahash")
                            {
                                if (!m_reader.Read())
                                    throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));

                                this.Metahash = m_reader.Value?.ToString();
                                this.Metasize = ReadJsonInt64Property(m_reader, "metasize");

                                if (!m_reader.Read())
                                    throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));

                                if (m_reader.TokenType == JsonToken.PropertyName && m_reader.Value != null && m_reader.Value.ToString() == "metablocklists")
                                {
                                    var metadatablocklisthashes = new List<string>();
                                    SkipJsonToken(m_reader, JsonToken.StartArray);

                                    if (!m_reader.Read())
                                        throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));
                                    
                                    while(m_reader.TokenType == JsonToken.String)
                                    {
                                        // The token is a string
                                        metadatablocklisthashes.Add((string)m_reader.Value!);
                                        if (!m_reader.Read())
                                            throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));
                                    }
                                    
                                    if (m_reader.TokenType != JsonToken.EndArray)
                                        throw new InvalidDataException(string.Format("Invalid JSON, unexpected token {1} found while reading entry {0}", this.Path, m_reader.TokenType));
                                    if (!m_reader.Read())
                                        throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));

                                    this.MetaBlocklistHashes = metadatablocklisthashes;
                                    this.Metablockhash = null;
                                }
                                else if (m_reader.TokenType == JsonToken.PropertyName && m_reader.Value != null && m_reader.Value.ToString() == "metablockhash")
                                {
                                    if (!m_reader.Read())
                                        throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));
                                    this.Metablockhash = m_reader.Value?.ToString();

                                    if (!m_reader.Read())
                                        throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));

                                    this.MetaBlocklistHashes = null;
                                }
                            }

                            if ((this.Type == FilelistEntryType.File || this.Type == FilelistEntryType.AlternateStream) && m_reader.TokenType == JsonToken.PropertyName && m_reader.Value != null && m_reader.Value.ToString() == "blocklists")
                            {
                                SkipJsonToken(m_reader, JsonToken.StartArray);
                                this.BlocklistHashes = new BlocklistHashEnumerable(m_reader);
                            }
                            else if ((this.Type == FilelistEntryType.File || this.Type == FilelistEntryType.AlternateStream) && m_reader.TokenType == JsonToken.PropertyName && m_reader.Value != null && m_reader.Value.ToString() == "blockhash")
                            {
                                if (!m_reader.Read())
                                    throw new InvalidDataException(string.Format("Invalid JSON, EOF found while reading entry {0}", this.Path));
                                
                                this.Blockhash = m_reader.Value?.ToString();
                                this.Blocksize = ReadJsonInt64Property(m_reader, "blocksize");
                                this.BlocklistHashes = null;
                            }
                            else
                            {
                                this.BlocklistHashes = null;
                                if (m_reader.TokenType != JsonToken.EndObject)
                                    throw new InvalidDataException(string.Format("Invalid JSON, expected EndObject, but found {0}, \"{1}\" while reading entry {2}", m_reader.TokenType, m_reader.Value, this.Path));
                            }
                        }
                    }
                }

                private readonly ICompression m_compression;
                private FileEntry? m_current;
                // Set by Reset; cleared on dispose
                private StreamReader m_stream = null!;
                // Set by Reset; cleared on dispose
                private JsonReader m_reader = null!;
                private bool m_done;
                private bool m_first;

                private readonly bool m_legacyNames;
                public FileEntryEnumerator(ICompression compression, bool legacyNames)
                {
                    m_compression = compression;
                    m_legacyNames = legacyNames;
                    this.Reset();
                }

                // Read only after MoveNext returned true
                public IFileEntry Current
                {
                    get { return m_current!; }
                }

                public void Dispose()
                {
                    if (m_reader != null)
                        try { m_reader.Close(); }
                        finally { m_reader = null!; }

                    if (m_stream != null)
                        try { m_stream.Dispose(); }
                        finally { m_stream = null!; }
                }

                object System.Collections.IEnumerator.Current
                {
                    get { return this.Current; }
                }

                public bool MoveNext()
                {
                    // An entry of an unknown type has no values that can be used, and maybe no path
                    while (ReadNextEntry())
                    {
                        if (m_current!.Type != FilelistEntryType.Unknown)
                            return true;

                        Logging.Log.WriteWarningMessage(LOGTAG, "SkippingUnknownFileEntry", null, "Skipping file-entry with unknown type {0}: {1}", m_current.TypeString, m_current.Path);
                    }

                    return false;
                }

                /// <summary>
                /// Reads the next entry, of any type, into <see cref="m_current"/>
                /// </summary>
                /// <returns><c>true</c> if an entry was read; <c>false</c> if there are no more entries</returns>
                private bool ReadNextEntry()
                {
                    if (m_done)
                        return false;

                    if (m_first)
                    {
                        m_first = false;
                    }
                    else
                    {
                        while (m_reader.TokenType != JsonToken.EndObject && m_reader.Read())
                        { /*skip */ }
                    }

                    if (!m_reader.Read())
                        throw new InvalidDataException("Invalid JSON, EOF found while reading hashes");

                    if (m_reader.TokenType == JsonToken.EndArray)
                    {
                        m_done = true;
                        m_current = null;
                        return false;
                    }

                    if (m_reader.TokenType != JsonToken.StartObject)
                        throw new InvalidDataException(string.Format("Invalid JSON, expected StartObject, but got {0}, {1}", m_reader.TokenType, m_reader.Value));

                    m_current = new FileEntry(m_reader, m_legacyNames);

                    return true;
                }

                public void Reset()
                {
                    this.Dispose();
                    m_stream = new StreamReader(OpenRequiredFile(m_compression, FILELIST));
                    m_reader = new JsonTextReader(m_stream);

                    SkipJsonToken(m_reader, JsonToken.StartArray);

                    m_current = null;
                    m_done = false;
                    m_first = true;
                }
            }

            private readonly ICompression m_compression;
            private readonly bool m_legacyNames;
            public FileEntryEnumerable(ICompression compression, bool legacyNames)
            {
                m_compression = compression;
                m_legacyNames = legacyNames;
            }

            public IEnumerator<IFileEntry> GetEnumerator()
            {
                return new FileEntryEnumerator(m_compression, m_legacyNames);
            }

            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator()
            {
                return this.GetEnumerator();
            }
        }

        private class ControlFileEnumerable : IEnumerable<KeyValuePair<string, Stream>>
        {
            private class ControlFileEnumerator : IEnumerator<KeyValuePair<string, Stream>>
            {
                private readonly ICompression m_compression;
                // Set by Reset
                private string[] m_files = null!;
                private long m_index;
                private KeyValuePair<string, Stream>? m_current;

                public ControlFileEnumerator(ICompression compression)
                {
                    m_compression = compression;
                    this.Reset();
                }

                // Read only after MoveNext returned true
                public KeyValuePair<string, Stream> Current { get { return m_current!.Value; } }
                object System.Collections.IEnumerator.Current { get { return this.Current; } }

                public void Dispose() 
                {
                    if (m_current != null)
                        try { m_current.Value.Value.Dispose(); }
                        finally { m_current = null; }
                }

                public bool MoveNext()
                {
                    if (m_index + 1 >= m_files.Length)
                        return false;
                    m_index++;

                    if (m_current != null)
                        try { m_current.Value.Value.Dispose(); }
                        finally { m_current = null; }

                    m_current = new KeyValuePair<string, Stream>(m_files[m_index].Substring(CONTROL_FILES_FOLDER.Length), OpenRequiredFile(m_compression, m_files[m_index]));
                    return true;
                }

                public void Reset()
                {
                    // Control files are written as "extra/<filename>", so any entry with a
                    // nested or relative path component is malformed and must not be exposed,
                    // as the name is later used to build a local filesystem path
                    m_files = m_compression.ListFiles(CONTROL_FILES_FOLDER)
                        .Where(x => IsValidControlFileName(x.Substring(CONTROL_FILES_FOLDER.Length)))
                        .ToArray();
                    m_index = -1;
                }

                /// <summary>
                /// Checks that a control file name is a plain filename without any path components
                /// </summary>
                /// <param name="name">The name, with the control file folder prefix removed</param>
                /// <returns><c>true</c> if the name is safe to use as a filename; <c>false</c> otherwise</returns>
                private static bool IsValidControlFileName(string name)
                {
                    if (string.IsNullOrWhiteSpace(name))
                        return false;
                    if (name == "." || name == "..")
                        return false;
                    if (name.IndexOf('/') >= 0 || name.IndexOf('\\') >= 0)
                        return false;
                    if (System.IO.Path.IsPathRooted(name))
                        return false;
                    return true;
                }
            }

            private readonly ICompression m_compression;
            public ControlFileEnumerable(ICompression compression)
            {
                m_compression = compression;
            }

            public IEnumerator<KeyValuePair<string, Stream>> GetEnumerator() { return new ControlFileEnumerator(m_compression); }
            System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return this.GetEnumerator(); }
        }

        public FilesetVolumeReader(ICompression compression, Options options)
            : base(compression, options)
        {
        }

        public FilesetVolumeReader(string compressor, string file, Options options, string? remoteName = null)
            : base(compressor, file, options, remoteName)
        {
        }

        /// <summary>
        /// The entries of the file list. On Linux and macOS the paths of a volume from another system or an
        /// older version are brought to the form of <see cref="RawFileName"/>, so a character in
        /// the range it uses for bytes keeps its meaning.
        /// </summary>
        public IEnumerable<IFileEntry> Files { get { return new FileEntryEnumerable(m_compression, !HasRawFileNames); } }

        public IEnumerable<KeyValuePair<string, Stream>> ControlFiles { get { return new ControlFileEnumerable(m_compression); } }
    }
}
