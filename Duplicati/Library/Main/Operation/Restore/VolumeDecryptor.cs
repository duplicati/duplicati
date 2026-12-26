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
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CoCoL;
using Duplicati.Library.Compression.ZipCompression;
using Duplicati.Library.Main.Volumes;

#nullable enable

namespace Duplicati.Library.Main.Operation.Restore
{

    /// <summary>
    /// Process that decrypts the volumes that the `VolumeDownloader` process has downloaded.
    /// </summary>
    internal class VolumeDecryptor
    {
        /// <summary>
        /// The log tag for this class.
        /// </summary>
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<VolumeDecryptor>();

        /// <summary>
        /// Runs the volume decryptor process.
        /// </summary>
        /// <param name="channels">The named channels for the restore operation.</param>
        /// <param name="backend">The backend manager.</param>
        /// <param name="options">The restore options.</param>
        public static Task RunAsync(Channels channels, IBackendManager backend, Options options)
        {
            return AutomationExtensions.RunTask(
            new
            {
                Input = channels.DecryptRequest.AsRead(),
                Output = channels.VolumeResponse.AsWrite()
            },
            async self =>
            {
                Stopwatch? sw_read = options.InternalProfiling ? new() : null;
                Stopwatch? sw_write = options.InternalProfiling ? new() : null;
                Stopwatch? sw_decrypt = options.InternalProfiling ? new() : null;
                Stopwatch? sw_bvr = options.InternalProfiling ? new() : null;
                Stopwatch? sw_vw = options.InternalProfiling ? new() : null;

                try
                {
                    while (true)
                    {
                        // Get the block request and volume from the `VolumeDownloader` process.
                        sw_read?.Start();
                        var (volume_id, volume_name, volume) = await self.Input.ReadAsync().ConfigureAwait(false);
                        sw_read?.Stop();
                        Logging.Log.WriteExplicitMessage(LOGTAG, "DecryptVolume", null, "Decrypting volume {0} (ID: {1})", volume_name, volume_id);

                        // Decrypt the volume.
                        sw_decrypt?.Start();
                        var tmpfile = backend.DecryptFile(volume, volume_name, options, dispose: true);
                        sw_decrypt?.Stop();
                        Logging.Log.WriteExplicitMessage(LOGTAG, "DecryptVolume", null, "Decrypted volume {0} (ID: {1})", volume_name, volume_id);

                        // TODO These two steps could be moved to another process to allow even more parallelism.
                        sw_bvr?.Start();
                        var bvr = OpenBlockVolume(options, tmpfile, volume_name);
                        sw_bvr?.Stop();
                        sw_vw?.Start();
                        var volume_wrapper = new VolumeWrapper(tmpfile, bvr);
                        sw_vw?.Stop();
                        Logging.Log.WriteExplicitMessage(LOGTAG, "BlockVolumeReader", null, "Created BlockVolumeReader for volume {0} (ID: {1})", volume_name, volume_id);

                        sw_write?.Start();
                        try
                        {
                            // Pass the decrypted volume to the `VolumeDecompressor` process.
                            await self.Output.WriteAsync((volume_id, volume_wrapper)).ConfigureAwait(false);
                        }
                        catch (Exception)
                        {
                            // The handoff failed, so no other process took ownership and nothing
                            // else will dispose the volume. Without this the decrypted temporary
                            // file stays open and is left behind, because the volume reader holds
                            // it without `FileShare.Delete` and `TempFile`'s finalizer therefore
                            // cannot delete it.
                            volume_wrapper.Dispose();
                            throw;
                        }
                        sw_write?.Stop();
                        Logging.Log.WriteExplicitMessage(LOGTAG, "DecryptVolume", null, "Passed decrypted volume {0} (ID: {1}) to next stage", volume_name, volume_id);
                    }
                }
                catch (RetiredException)
                {
                    Logging.Log.WriteVerboseMessage(LOGTAG, "RetiredProcess", null, "Volume decryptor retired");

                    // When the retirement came from downstream, a downloader can still be waiting to hand
                    // over its next item, and nothing will read it now. On a normal end the input is
                    // already retired and read empty, so this does nothing.
                    await self.Input.RetireAsync(true).ConfigureAwait(false);

                    if (options.InternalProfiling)
                    {
                        Logging.Log.WriteProfilingMessage(LOGTAG, "InternalTimings", $"Read: {sw_read!.ElapsedMilliseconds}ms, Decrypt: {sw_decrypt!.ElapsedMilliseconds}ms, BlockVolumeReader: {sw_bvr!.ElapsedMilliseconds}ms, VolumeWrapper: {sw_vw!.ElapsedMilliseconds}ms, Write: {sw_write!.ElapsedMilliseconds}ms");
                    }
                }
                catch (Exception ex)
                {
                    Logging.Log.WriteErrorMessage(LOGTAG, "DecryptionError", ex, "Error during decryption");
                    // A downloader may be waiting to hand over its next volume, and a plain `Retire`
                    // waits for the buffered volumes to be read first. With the decryptors gone
                    // nothing reads them, so the downloader would wait forever.
                    await self.Input.RetireAsync(true).ConfigureAwait(false);
                    self.Output.Retire();
                    throw;
                }
            });
        }

        /// <summary>
        /// Opens a decrypted block volume.
        /// </summary>
        /// <remarks>
        /// A restore keeps every volume open while blocks in it are still needed, which is often
        /// all of them until the end. The regular ZIP reader keeps about 500 bytes for every
        /// block in a volume, so a ZIP volume is read with a compact index instead (#7538). The
        /// regular reader is used for archives the compact one does not read, and when the user
        /// chose the SharpCompress library.
        /// </remarks>
        /// <param name="options">The restore options.</param>
        /// <param name="file">The decrypted volume.</param>
        /// <param name="volume_name">The remote name of the volume, which tells how it is compressed.</param>
        /// <returns>The reader for the volume.</returns>
        internal static BlockVolumeReader OpenBlockVolume(Options options, string file, string volume_name)
        {
            // The module can be changed on an existing backup, so the volumes of one restore can
            // use different modules, and only the name of a volume tells which one it uses
            var compressionModule = RestoreHandler.GetCompressionModule(volume_name);

            if (string.Equals(compressionModule, "zip", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(options.RawOptions.GetValueOrDefault("zip-compression-library"), "SharpCompress", StringComparison.OrdinalIgnoreCase))
            {
                var compact = CentralDirectoryZipReader.TryOpen(file, options.RawOptions);
                if (compact != null)
                {
                    try
                    {
                        return new BlockVolumeReader(compact, options, disposeCompression: true);
                    }
                    catch
                    {
                        compact.Dispose();
                        throw;
                    }
                }
            }

            return new BlockVolumeReader(compressionModule, file, options, volume_name);
        }
    }

}