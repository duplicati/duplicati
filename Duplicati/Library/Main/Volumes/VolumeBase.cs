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
using Newtonsoft.Json;

namespace Duplicati.Library.Main.Volumes
{
    public abstract class VolumeBase
    {
        public class FilesetData
        {
            [JsonProperty("IsFullBackup")]
            public bool IsFullBackup { get; set; } = true;

            /// <summary>
            /// The time of the fileset, when it is not the time in the filename.
            /// A file is never given a name that has been used before, so a replacement
            /// dlist file gets a new name and therefore a new time. Recording the fileset
            /// time here keeps it available after a database recreate, which otherwise
            /// takes the time from the filename. Absent means: use the filename.
            /// </summary>
            [JsonProperty("Timestamp", NullValueHandling = NullValueHandling.Ignore)]
            public string? Timestamp { get; set; }

            /// <summary>
            /// The number of source paths the backup could not read and left out of this version.
            /// Absent when the version was written by an older version, or the backup failed
            /// on too many paths to tell.
            /// </summary>
            [JsonProperty("SkippedPaths", NullValueHandling = NullValueHandling.Ignore)]
            public long? SkippedPaths { get; set; }

            /// <summary>
            /// The number of source paths that are in this version, but had a problem when
            /// the backup read them, such as metadata that could not be read. Absent like <see cref="SkippedPaths"/>.
            /// </summary>
            [JsonProperty("IncompletePaths", NullValueHandling = NullValueHandling.Ignore)]
            public long? IncompletePaths { get; set; }

            public static string GetFilesetInstance(bool isFullBackup = true, DateTime? filesetTime = null, FilesetPathCounts? pathCounts = null)
            {
                return JsonConvert.SerializeObject(new FilesetData
                {
                    IsFullBackup = isFullBackup,
                    Timestamp = filesetTime.HasValue
                        ? Library.Utility.Utility.SerializeDateTime(filesetTime.Value)
                        : null,
                    SkippedPaths = pathCounts?.Skipped,
                    IncompletePaths = pathCounts?.Incomplete
                });
            }

            /// <summary>
            /// Gets the recorded path counts, if the dlist file carries them.
            /// </summary>
            /// <returns>The path counts, or null when they are absent.</returns>
            public FilesetPathCounts? GetPathCounts()
                => SkippedPaths.HasValue && IncompletePaths.HasValue
                    ? new FilesetPathCounts(SkippedPaths.Value, IncompletePaths.Value)
                    : null;

            /// <summary>
            /// Gets the recorded fileset time, if the dlist file carries one.
            /// </summary>
            /// <returns>The fileset time, or null when it is absent or unreadable.</returns>
            public DateTime? GetFilesetTime()
                => !string.IsNullOrWhiteSpace(Timestamp) && Library.Utility.Utility.TryDeserializeDateTime(Timestamp, out var t)
                    ? t
                    : null;
        }

        protected class ManifestData
        {
            public const string ENCODING = "utf8";
            public const long VERSION = 2;

            /// <summary>
            /// The value of <see cref="PathEncoding"/> for names written as in <see cref="Library.Common.IO.RawFileName"/>
            /// </summary>
            public const long RAW_PATH_ENCODING = 1;

            public long Version;
            public string? Created;
            public string? Encoding;
            public long Blocksize;
            public string? BlockHash;
            public string? FileHash;
            public string? AppVersion;

            /// <summary>
            /// The form of the paths in the volume. <see cref="RAW_PATH_ENCODING"/> when a byte of a
            /// name that has no valid UTF-8 form is written as in <see cref="Library.Common.IO.RawFileName"/>.
            /// Absent in volumes from older versions,
            /// where a character in the range of those bytes is a real character of the name.
            /// Older versions ignore the field, so they can still read the volume.
            /// </summary>
            [JsonProperty(NullValueHandling = NullValueHandling.Ignore)]
            public long? PathEncoding;

            /// <summary>
            /// Returns the manifest of a new volume
            /// </summary>
            /// <param name="blocksize">The block size</param>
            /// <param name="blockhash">The block hash algorithm</param>
            /// <param name="filehash">The file hash algorithm</param>
            /// <param name="rawFileNames"><c>true</c> if the paths in the volume are written as in <see cref="Library.Common.IO.RawFileName"/></param>
            /// <returns>The manifest as JSON</returns>
            public static string GetManifestInstance(long blocksize, string blockhash, string filehash, bool rawFileNames)
            {
                return JsonConvert.SerializeObject(new ManifestData()
                {
                    Version = VERSION,
                    Encoding = ENCODING,
                    Blocksize = blocksize,
                    Created = Library.Utility.Utility.SerializeDateTime(DateTime.UtcNow),
                    BlockHash = blockhash,
                    FileHash = filehash,
                    AppVersion = System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(),
                    PathEncoding = rawFileNames ? RAW_PATH_ENCODING : null
                });
            }

            /// <summary>
            /// <c>true</c> if the manifest says the paths are written as in <see cref="Library.Common.IO.RawFileName"/>
            /// </summary>
            [JsonIgnore]
            public bool HasRawFileNames => PathEncoding == RAW_PATH_ENCODING;

            /// <summary>
            /// Reads a manifest
            /// </summary>
            /// <param name="manifest">The manifest as JSON</param>
            /// <returns>The manifest</returns>
            public static ManifestData Parse(string manifest)
                => JsonConvert.DeserializeObject<ManifestData>(manifest) ?? throw new InvalidManifestException("The manifest file holds no data");

            public static void VerifyManifest(string manifest, long blocksize, string blockhash, string filehash)
                => VerifyManifest(Parse(manifest), blocksize, blockhash, filehash);

            /// <summary>
            /// Checks that a manifest matches the options
            /// </summary>
            /// <param name="d">The manifest</param>
            /// <param name="blocksize">The block size</param>
            /// <param name="blockhash">The block hash algorithm</param>
            /// <param name="filehash">The file hash algorithm</param>
            public static void VerifyManifest(ManifestData d, long blocksize, string blockhash, string filehash)
            {
                if (d.Version > VERSION)
                    throw new InvalidManifestException("Version", d.Version.ToString(), VERSION.ToString());
                if (d.Encoding != ENCODING)
                    throw new InvalidManifestException("Encoding", d.Encoding, ENCODING);
                if (d.Blocksize != blocksize)
                    throw new InvalidManifestException("Blocksize", d.Blocksize.ToString(), blocksize.ToString());
                if (d.BlockHash != blockhash)
                    throw new InvalidManifestException("BlockHash", d.BlockHash, blockhash);
                if (d.FileHash != filehash)
                    throw new InvalidManifestException("FileHash", d.FileHash, filehash);
            }
        }

        private class ParsedVolume : IParsedVolume
        {
            public RemoteVolumeType FileType { get; private set; }
            public string Prefix { get; private set; } = null!;
            public string? Guid { get; private set; }
            public DateTime Time { get; private set; }
            public string CompressionModule { get; private set; } = null!;
            public string? EncryptionModule { get; private set; }
            public Library.Interface.IFileEntry? File { get; private set; }
            public bool IsParity { get; private set; }
            public string? ParityModule { get; private set; }

            internal static readonly IDictionary<RemoteVolumeType, string> REMOTE_TYPENAME_MAP;
            internal static readonly IDictionary<string, RemoteVolumeType> REVERSE_REMOTE_TYPENAME_MAP;
            private static readonly System.Text.RegularExpressions.Regex FILENAME_REGEXP;
            private static readonly System.Text.RegularExpressions.Regex FILENAME_REGEXP_IGNORE_CASE;

            static ParsedVolume()
            {
                var dict = new Dictionary<RemoteVolumeType, string>();
                dict[RemoteVolumeType.Blocks] = "dblock";
                dict[RemoteVolumeType.Files] = "dlist";
                dict[RemoteVolumeType.Index] = "dindex";

                var reversedict = new Dictionary<string, RemoteVolumeType>(System.StringComparer.OrdinalIgnoreCase);
                foreach (var x in dict)
                    reversedict[x.Value] = x.Key;

                REMOTE_TYPENAME_MAP = dict;
                REVERSE_REMOTE_TYPENAME_MAP = reversedict;
                // The encryption module is a single extension, so a volume that has been
                // renamed by appending to the name ("*.aes.bak", "*.aes (1)") is not a volume
                // The compression module is likewise a plain extension. A name from the remote
                // storage is not trusted, so whitespace, quotes and path separators are not part
                // of a volume name
                var pattern = @"(?<prefix>[^\-]+)\-(([i|b|I|B](?<guid>[0-9A-Fa-f]+))|((?<time>\d{8}T\d{6}Z)))\.(?<filetype>(" + string.Join(")|(", dict.Values) + @"))\.(?<compression>[\w\-]+)(\.(?<encryption>[\w\-]+))?";
                FILENAME_REGEXP = new System.Text.RegularExpressions.Regex(pattern);
                FILENAME_REGEXP_IGNORE_CASE = new System.Text.RegularExpressions.Regex(pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }

            private ParsedVolume() { }

            public static IParsedVolume? Parse(string filename, Library.Interface.IFileEntry? file = null, bool caseInsensitive = false)
            {
                // A parity companion file is named "<data volume name>.<parityextension>".
                // Because the main filename regex has a greedy encryption group, it would
                // otherwise mis-parse a parity file as a data volume with a bogus encryption
                // module. So a parity suffix is detected and stripped first, and the remainder
                // is parsed as the owning data volume.
                var parityModule = MatchParitySuffix(filename);
                var dataname = parityModule == null ? filename : filename.Substring(0, filename.Length - parityModule.Length - 1);

                var m = (caseInsensitive ? FILENAME_REGEXP_IGNORE_CASE : FILENAME_REGEXP).Match(dataname);
                if (!m.Success || m.Length != dataname.Length)
                    return null;

                RemoteVolumeType t;
                if (!REVERSE_REMOTE_TYPENAME_MAP.TryGetValue(m.Groups["filetype"].Value, out t))
                    return null;

                return new ParsedVolume()
                {
                    Prefix = m.Groups["prefix"].Value,
                    FileType = t,
                    Guid = m.Groups["guid"].Success ? m.Groups["guid"].Value : null,
                    Time = m.Groups["time"].Success ? Library.Utility.Utility.DeserializeDateTime(caseInsensitive ? m.Groups["time"].Value.ToUpperInvariant() : m.Groups["time"].Value).ToUniversalTime() : new DateTime(0, DateTimeKind.Utc),
                    CompressionModule = m.Groups["compression"].Value,
                    EncryptionModule = m.Groups["encryption"].Success ? m.Groups["encryption"].Value : null,
                    IsParity = parityModule != null,
                    ParityModule = parityModule,
                    File = file
                };
            }

            /// <summary>
            /// Returns the parity module key if the filename ends with a registered parity
            /// module extension, otherwise null.
            /// </summary>
            /// <param name="filename">The filename to inspect</param>
            private static string? MatchParitySuffix(string filename)
            {
                var idx = filename.LastIndexOf('.');
                if (idx < 0 || idx == filename.Length - 1)
                    return null;

                var ext = filename.Substring(idx + 1);
                foreach (var key in DynamicLoader.ParityLoader.Keys)
                    if (string.Equals(key, ext, StringComparison.OrdinalIgnoreCase))
                        return key;

                return null;
            }
        }

        public static string GenerateFilename(RemoteVolumeType filetype, Options options, string? guid, DateTime timestamp)
        {
            return GenerateFilename(filetype, options.Prefix, guid, timestamp, options.CompressionModule, options.NoEncryption ? null : options.EncryptionModule);
        }

        public static string GenerateFilename(RemoteVolumeType filetype, string prefix, string? guid, DateTime timestamp, string compressionmodule, string? encryptionmodule)
        {
            string volumename;

            if (filetype == RemoteVolumeType.Files)
                volumename = prefix + "-" + Library.Utility.Utility.SerializeDateTime(timestamp) + "." + (ParsedVolume.REMOTE_TYPENAME_MAP[filetype]) + "." + compressionmodule;
            else
                volumename = prefix + "-" + (filetype == RemoteVolumeType.Blocks ? "b" : "i") + guid + "." + (ParsedVolume.REMOTE_TYPENAME_MAP[filetype]) + "." + compressionmodule;

            if (!string.IsNullOrEmpty(encryptionmodule))
                volumename += "." + encryptionmodule;

            return volumename;
        }

        /// <summary>
        /// Generates the filename of the parity companion file for a data volume.
        /// The parity file is named "&lt;data volume name&gt;.&lt;parity extension&gt;".
        /// </summary>
        /// <param name="dataVolumeName">The full name of the data volume being protected</param>
        /// <param name="parityExtension">The parity module extension (e.g. "par2")</param>
        public static string GenerateParityFilename(string dataVolumeName, string parityExtension)
        {
            return dataVolumeName + "." + parityExtension;
        }

        public static IParsedVolume? ParseFilename(Library.Interface.IFileEntry file)
        {
            return ParsedVolume.Parse(file.Name, file);
        }

        public static IParsedVolume? ParseFilename(Library.Interface.IFileEntry file, bool caseInsensitive)
        {
            return ParsedVolume.Parse(file.Name, file, caseInsensitive);
        }

        public static IParsedVolume? ParseFilename(string filename)
        {
            return ParsedVolume.Parse(filename);
        }

        public static IParsedVolume? ParseFilename(string filename, bool caseInsensitive)
        {
            return ParsedVolume.Parse(filename, caseInsensitive: caseInsensitive);
        }

        protected const string FILESET_FILENAME = "fileset";
        protected const string MANIFEST_FILENAME = "manifest";
        protected const string FILELIST = "filelist.json";
        protected const string LABELS_FILENAME = "labels.json";
        /// <summary>
        /// The source paths the backup of the version failed on
        /// </summary>
        protected const string FAILED_PATHS_FILENAME = "failed-paths.json";

        protected const string INDEX_VOLUME_FOLDER = "vol/";
        protected const string INDEX_BLOCKLIST_FOLDER = "list/";

        protected const string CONTROL_FILES_FOLDER = "extra/";

        public static readonly System.Text.Encoding ENCODING = System.Text.Encoding.UTF8;
        protected readonly long m_blocksize;
        protected readonly string m_blockhash;
        protected readonly string m_filehash;
        protected readonly long m_blockhashsize;

        protected VolumeBase(Options options)
        {
            m_blocksize = options.Blocksize;
            m_blockhash = options.BlockHashAlgorithm;
            m_filehash = options.FileHashAlgorithm;
            m_blockhashsize = options.BlockhashSize;
        }
    }
}
