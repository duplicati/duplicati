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
using Newtonsoft.Json;
using Duplicati.Library.Interface;
using Duplicati.Library.Main.Database.Local;
using Duplicati.Library.Main.Operation.Common;
using System.Threading.Tasks;
using System.Threading;

namespace Duplicati.Library.Main.Volumes
{
    public class FilesetVolumeWriter : VolumeWriterBase
    {
        private readonly Library.Utility.TempFile m_tempFile;
        private readonly Stream m_tempStream;
        // Cleared when the volume is closed; nothing is written after that
        private StreamWriter m_streamwriter;
        private readonly JsonWriter m_writer;
        private long m_filecount;
        private long m_foldercount;

        public override RemoteVolumeType FileType { get { return RemoteVolumeType.Files; } }

        /// <summary>
        /// Checks if a remote name is already in use. A failed upload is retried under a new
        /// name, and a dlist name is only a time, so the new name has to be checked against the
        /// names that are taken.
        /// </summary>
        public Func<string, CancellationToken, Task<bool>>? IsRemoteNameTaken { get; set; }

        /// <summary>
        /// Creates a dlist file
        /// </summary>
        /// <param name="options">The options</param>
        /// <param name="timestamp">The time of the fileset</param>
        /// <param name="rawFileNames"><c>true</c> if the paths are written as in <see cref="Library.Common.IO.RawFileName"/>, as the local database says (see <see cref="LocalDatabase.HasRawFileNamesAsync"/>)</param>
        public FilesetVolumeWriter(Options options, DateTime timestamp, bool rawFileNames)
            : base(options, timestamp, rawFileNames)
        {
            m_tempFile = new Library.Utility.TempFile();
            m_tempStream = File.Open(m_tempFile, FileMode.Create, FileAccess.ReadWrite);
            m_streamwriter = new StreamWriter(m_tempStream, ENCODING);
            m_writer = new JsonTextWriter(m_streamwriter);
            m_writer.WriteStartArray();
        }

        private void WriteMetaProperties(string? metahash, long metasize, string? metablockhash, IEnumerable<string>? metablocklisthashes)
        {
            if (string.IsNullOrWhiteSpace(metahash))
                throw new ArgumentNullException(nameof(metahash));
            m_writer.WritePropertyName("metahash");
            m_writer.WriteValue(metahash);
            m_writer.WritePropertyName("metasize");
            m_writer.WriteValue(metasize);

            if (metablocklisthashes != null)
            {
                // Slightly awkward, but we avoid writing if there are no entries.
                using (var en = metablocklisthashes.GetEnumerator())
                {
                    if (en.MoveNext() && !string.IsNullOrEmpty(en.Current))
                    {
                        m_writer.WritePropertyName("metablocklists");
                        m_writer.WriteStartArray();
                        m_writer.WriteValue(en.Current);
                        while (en.MoveNext())
                            m_writer.WriteValue(en.Current);
                        m_writer.WriteEndArray();
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(metablockhash))
            {
                m_writer.WritePropertyName("metablockhash");
                m_writer.WriteValue(metablockhash);
            }
        }

        public Task AddFileAsync(string name, string? filehash, long size, DateTime lastmodified, string? metahash, long metasize, string? metablockhash, string? blockhash, long blocksize, IAsyncEnumerable<string>? blocklisthashes, IEnumerable<string>? metablocklisthashes)
            => AddFileEntryAsync(FilelistEntryType.File, name, filehash, size, lastmodified, metahash, metasize, metablockhash, blockhash, blocksize, blocklisthashes, metablocklisthashes);

        public Task AddAlternateStreamAsync(string name, string? filehash, long size, DateTime lastmodified, string? metahash, string? metablockhash, long metasize, string? blockhash, long blocksize, IAsyncEnumerable<string>? blocklisthashes, IEnumerable<string>? metablocklisthashes)
            => AddFileEntryAsync(FilelistEntryType.AlternateStream, name, filehash, size, lastmodified, metahash, metasize, metablockhash, blockhash, blocksize, blocklisthashes, metablocklisthashes);

        private async Task AddFileEntryAsync(FilelistEntryType type, string name, string? filehash, long size, DateTime lastmodified, string? metahash, long metasize, string? metablockhash, string? blockhash, long blocksize, IAsyncEnumerable<string>? blocklisthashes, IEnumerable<string>? metablocklisthashes)
        {
            m_filecount++;
            m_writer.WriteStartObject();
            m_writer.WritePropertyName("type");
            m_writer.WriteValue(type.ToString());
            m_writer.WritePropertyName("path");
            m_writer.WriteValue(name);
            m_writer.WritePropertyName("hash");
            m_writer.WriteValue(filehash);
            m_writer.WritePropertyName("size");
            m_writer.WriteValue(size);
            m_writer.WritePropertyName("time");
            m_writer.WriteValue(Library.Utility.Utility.SerializeDateTime(lastmodified));
            WriteMetaProperties(metahash, metasize, metablockhash, metablocklisthashes);

            if (blocklisthashes != null)
            {
                //Slightly awkward, but we avoid writing if there are no entries
                await using (var en = blocklisthashes.GetAsyncEnumerator())
                {
                    if (await en.MoveNextAsync().ConfigureAwait(false) && !string.IsNullOrEmpty(en.Current))
                    {
                        m_writer.WritePropertyName("blocklists");
                        m_writer.WriteStartArray();
                        m_writer.WriteValue(en.Current);
                        while (await en.MoveNextAsync().ConfigureAwait(false))
                            m_writer.WriteValue(en.Current);
                        m_writer.WriteEndArray();
                    }
                }
            }
            else if (!string.IsNullOrWhiteSpace(blockhash))
            {
                m_writer.WritePropertyName("blockhash");
                m_writer.WriteValue(blockhash);
                m_writer.WritePropertyName("blocksize");
                m_writer.WriteValue(blocksize);
            }

            m_writer.WriteEndObject();
        }

        public void AddDirectory(string name, string? metahash, long metasize, string? metablockhash, IEnumerable<string>? metablocklisthashes)
        {
            AddMetaEntry(FilelistEntryType.Folder, name, metahash, metasize, metablockhash, metablocklisthashes);
        }

        public void AddMetaEntry(FilelistEntryType type, string name, string? metahash, long metasize, string? metablockhash, IEnumerable<string>? metablocklisthashes)
        {
            m_foldercount++;
            m_writer.WriteStartObject();
            m_writer.WritePropertyName("type");
            m_writer.WriteValue(type.ToString());
            m_writer.WritePropertyName("path");
            m_writer.WriteValue(name);
            WriteMetaProperties(metahash, metasize, metablockhash, metablocklisthashes);

            m_writer.WriteEndObject();
        }

        public override void Close()
        {
            if (m_streamwriter != null)
            {
                this.AddFilelistFile();
            }

            if (m_tempStream != null)
            {
                m_tempStream.Dispose();
            }

            if (m_tempFile != null)
            {
                m_tempFile.Dispose();
            }

            base.Close();
        }

        private void AddFilelistFile()
        {
            m_writer.WriteEndArray();
            m_writer.Flush();
            m_streamwriter.Flush();

            try
            {
                using (Stream sr = m_compression.CreateFile(FILELIST, CompressionHint.Compressible, DateTime.UtcNow))
                {
                    m_tempStream.Seek(0, SeekOrigin.Begin);
                    m_tempStream.CopyTo(sr);
                    sr.Flush();
                }
            }
            finally
            {
                m_writer.Close();
                m_streamwriter.Dispose();
                m_streamwriter = null!;
            }
        }

        public void AddControlFile(string localfile, CompressionHint hint, string? filename = null)
        {
            filename = filename ?? System.IO.Path.GetFileName(localfile);
            using (var t = m_compression.CreateFile(CONTROL_FILES_FOLDER + filename, hint, DateTime.UtcNow))
            using (var s = System.IO.File.OpenRead(localfile))
                Library.Utility.Utility.CopyStream(s, t);
        }

        public override void Dispose()
        {
            this.Close();
            base.Dispose();
        }

        public long FileCount { get { return m_filecount; } }
        public long FolderCount { get { return m_foldercount; } }

        public void AddSymlink(string name, string? metahash, long metasize, string? metablockhash, IEnumerable<string>? metablocklisthashes)
        {
            AddMetaEntry(FilelistEntryType.Symlink, name, metahash, metasize, metablockhash, metablocklisthashes);
        }

        /// <summary>
        /// Writes the fileset file into the volume.
        /// </summary>
        /// <param name="isFullBackup">Whether the fileset is a full backup.</param>
        /// <param name="filesetTime">
        /// The time of the fileset, when it differs from the time in this volume's filename.
        /// Only needed when replacing a dlist file, which has to be given a new name and
        /// therefore a new time. Leave it out when the fileset has the time of the filename.
        /// </param>
        /// <param name="pathCounts">The source paths the backup had problems with, when they are known</param>
        public void CreateFilesetFile(bool isFullBackup, DateTime? filesetTime = null, FilesetPathCounts? pathCounts = null)
        {
            // The time is recorded even when it is the time in the filename: a failed upload
            // is retried under a later name, and a recreate would otherwise take that time.
            using (var sr = new StreamWriter(this.m_compression.CreateFile(FILESET_FILENAME, CompressionHint.Compressible, DateTime.UtcNow), ENCODING))
            {
                // The name was made by this writer, so it parses
                sr.Write(FilesetData.GetFilesetInstance(isFullBackup, filesetTime ?? ParseFilename(RemoteFilename)!.Time, pathCounts));
            }
        }

        /// <summary>
        /// Adds the file with the source paths the backup failed on, if there are any.
        /// </summary>
        /// <param name="paths">The paths</param>
        public void AddFailedPathsFile(IReadOnlyCollection<FilesetFailedPath> paths)
        {
            if (paths.Count == 0)
                return;

            using (var sr = new StreamWriter(this.m_compression.CreateFile(FAILED_PATHS_FILENAME, CompressionHint.Compressible, DateTime.UtcNow), ENCODING))
                sr.Write(JsonConvert.SerializeObject(paths));
        }

        /// <summary>
        /// Adds the labels.json file to the volume, containing the labels of all backup versions.
        /// </summary>
        /// <param name="labels">The labels to write, where the key is the backup timestamp and the value is the label.</param>
        public void AddLabelsFile(IEnumerable<KeyValuePair<DateTime, string>> labels)
        {
            var data = labels.ToDictionary(
                x => Library.Utility.Utility.SerializeDateTime(x.Key.ToUniversalTime()),
                x => x.Value);

            using (var sr = new StreamWriter(this.m_compression.CreateFile(LABELS_FILENAME, CompressionHint.Compressible, DateTime.UtcNow), ENCODING))
            {
                sr.Write(JsonConvert.SerializeObject(data));
            }
        }

        /// <summary>
        /// Adds the labels in the database to the volume, if there are any. A database recreate reads
        /// the labels from the newest filelist only, so a filelist that is written again must have them.
        /// </summary>
        /// <param name="database">The database to read the labels from</param>
        /// <param name="replaced">The time of a fileset that this volume replaces under another time, or null</param>
        /// <param name="replacement">The time that the label of the replaced fileset is recorded under, or null</param>
        /// <param name="cancellationToken">The cancellation token to use for the operation</param>
        /// <returns>A task that completes when the labels are added</returns>
        internal async Task AddLabelsFileAsync(LocalDatabase database, DateTime? replaced, DateTime? replacement, CancellationToken cancellationToken)
        {
            // The replaced fileset has the label in the database until it is removed, and it is gone
            // when this volume is the one that is read
            var labels = await database.GetFilesetLabelsAsync(cancellationToken)
                .Where(x => replacement == null || x.Key.ToUniversalTime() != replacement.Value.ToUniversalTime())
                .Select(x => replaced != null && replacement != null && x.Key.ToUniversalTime() == replaced.Value.ToUniversalTime()
                    ? new KeyValuePair<DateTime, string>(replacement.Value, x.Value)
                    : x)
                .ToArrayAsync(cancellationToken)
                .ConfigureAwait(false);
            if (labels.Length > 0)
                AddLabelsFile(labels);
        }

        /// <summary>
        /// Checks remote names against the volumes registered in the database
        /// </summary>
        /// <param name="database">The database to check for clashes</param>
        /// <returns>A function that tells if a remote name is taken</returns>
        internal static Func<string, CancellationToken, Task<bool>> NameTakenIn(DatabaseCommon database)
            => async (name, cancellationToken) => await database.GetRemoteVolumeIDAsync(name, cancellationToken).ConfigureAwait(false) >= 0;

        /// <summary>
        /// Checks remote names against the volumes registered in the database
        /// </summary>
        /// <param name="database">The database to check for clashes</param>
        /// <returns>A function that tells if a remote name is taken</returns>
        internal static Func<string, CancellationToken, Task<bool>> NameTakenIn(LocalDatabase database)
            => async (name, cancellationToken) => await database.GetRemoteVolumeIDAsync(name, cancellationToken).ConfigureAwait(false) >= 0;

        /// <summary>
        /// Probes for an unused filename, using the current time as a starting point
        /// </summary>
        /// <param name="database">The database to check for clashes</param>
        /// <param name="options">The options to use for the filename</param>
        /// <param name="start">The starting time to probe from</param>
        /// <param name="cancellationToken">The cancellation token to use for the operation</param>
        /// <param name="increment">The time to increment by each probe</param>
        /// <param name="maxTries">The maximum number of tries to probe</param>
        /// <returns>The first unused filename</returns>
        internal static Task<DateTime> ProbeUnusedFilenameNameAsync(DatabaseCommon database, Options options, DateTime start, CancellationToken cancellationToken, TimeSpan increment = default, int maxTries = 60)
            => ProbeUnusedFilenameNameAsync((name, CancellationToken) => database.GetRemoteVolumeIDAsync(name, cancellationToken), options, start, cancellationToken, increment, maxTries);

        /// <summary>
        /// Probes for an unused filename, using the current time as a starting point.
        /// </summary>
        /// <param name="database">The database to check for clashes.</param>
        /// <param name="options">The options to use for the filename.</param>
        /// <param name="start">The starting time to probe from.</param>
        /// <param name="increment">The time to increment by each probe.</param>
        /// <param name="maxTries">The maximum number of tries to probe.</param>
        /// <returns>A task that when awaited returns the first unused filename.</returns>
        internal static async Task<DateTime> ProbeUnusedFilenameNameAsync(LocalDatabase database, Options options, DateTime start, CancellationToken cancellationToken, TimeSpan increment = default, int maxTries = 60)
            => await ProbeUnusedFilenameNameAsync(database.GetRemoteVolumeIDAsync, options, start, cancellationToken, increment, maxTries)
                .ConfigureAwait(false);

        /// <summary>
        /// Probes for an unused filename, using the current time as a starting point
        /// </summary>
        /// <param name="ProbeForId">The function to use to probe for the ID</param>
        /// <param name="options">The options to use for the filename</param>
        /// <param name="start">The starting time to probe from</param>
        /// <param name="increment">The time to increment by each probe</param>
        /// <param name="maxTries">The maximum number of tries to probe</param>
        /// <returns>The first unused filename</returns>
        private static async Task<DateTime> ProbeUnusedFilenameNameAsync(Func<string, CancellationToken, Task<long>> ProbeForId, Options options, DateTime start, CancellationToken cancellationToken, TimeSpan increment = default, int maxTries = 60)
        {
            if (increment == default)
                increment = TimeSpan.FromSeconds(1);

            var time = start;

            for (var s = 0; s < maxTries; s++)
            {
                var id = await ProbeForId(GenerateFilename(RemoteVolumeType.Files, options, null, time), cancellationToken).ConfigureAwait(false);
                if (id < 0)
                    return time;

                time += increment;
            }

            throw new UserInformationException($"Failed to find an unused filename, tried {increment} * {maxTries} from {start}", "FailedToFindUnusedFilename");

        }

        /// <summary>
        /// Finds a time for a fileset that replaces an existing one, so its filelist gets a name of its own
        /// while the fileset stays between its neighbours. The seconds after the original time are tried
        /// first, then the seconds before it.
        /// </summary>
        /// <remarks>
        /// Every rewrite moves a fileset by at least a second, and the replaced name stays registered, so
        /// trying only the later seconds runs into the next fileset after a few rewrites.
        /// </remarks>
        /// <param name="isUsed">Tells whether a filelist name is taken</param>
        /// <param name="options">The options to use for the filename</param>
        /// <param name="original">The time of the fileset that is replaced</param>
        /// <param name="previous">The time of the fileset before it, or <c>null</c> if it is the oldest</param>
        /// <param name="next">The time of the fileset after it, or <c>null</c> if it is the newest</param>
        /// <param name="cancellationToken">The cancellation token to use for the operation</param>
        /// <param name="maxTries">The maximum number of seconds to try in each direction</param>
        /// <returns>The time to use, or <c>null</c> if no second between the neighbours is free</returns>
        internal static async Task<DateTime?> FindUnusedReplacementTimeAsync(Func<string, CancellationToken, Task<bool>> isUsed, Options options, DateTime original, DateTime? previous, DateTime? next, CancellationToken cancellationToken, int maxTries = 60)
        {
            var increment = TimeSpan.FromSeconds(1);

            for (var (time, s) = (original + increment, 0); s < maxTries && (next == null || time < next); time += increment, s++)
                if (!await isUsed(GenerateFilename(RemoteVolumeType.Files, options, null, time), cancellationToken).ConfigureAwait(false))
                    return time;

            for (var (time, s) = (original - increment, 0); s < maxTries && (previous == null || time > previous); time -= increment, s++)
                if (!await isUsed(GenerateFilename(RemoteVolumeType.Files, options, null, time), cancellationToken).ConfigureAwait(false))
                    return time;

            return null;
        }
    }
}
