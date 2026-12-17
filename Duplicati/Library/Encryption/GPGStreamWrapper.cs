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
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace Duplicati.Library.Encryption
{
    internal class GPGStreamWrapper : Utility.OverrideableStream
    {
        private System.Diagnostics.Process? m_p;
        private Task? m_copier;
        private Task<string>? m_stderr;
        private readonly bool m_decrypting;
        private readonly string? m_refusePublicKeyForModule;

        /// <summary>
        /// What the lines start with that GPG writes because of --status-fd
        /// </summary>
        private const string STATUS_PREFIX = "[GNUPG:] ";

        /// <summary>
        /// Wraps a crypto stream, ensuring that it is correctly disposed
        /// </summary>
        /// <param name="p">The GPG process</param>
        /// <param name="copier">The task that copies the other end of the GPG process</param>
        /// <param name="stderr">The task that reads the GPG error output</param>
        /// <param name="basestream">The stream to wrap</param>
        /// <param name="decrypting">True if GPG decrypts, so a failure is a decryption error</param>
        /// <param name="refusePublicKeyForModule">The encryption module of the backup, if a file encrypted to a public key is refused; otherwise null</param>
        public GPGStreamWrapper(System.Diagnostics.Process p, Task copier, Task<string> stderr, Stream basestream, bool decrypting, string? refusePublicKeyForModule)
            : base(basestream)
        {
            if (p == null)
                throw new NullReferenceException("p");
            if (copier == null)
                throw new NullReferenceException("copier");
            if (stderr == null)
                throw new NullReferenceException("stderr");

            m_p = p;
            m_copier = copier;
            m_stderr = stderr;
            m_decrypting = decrypting;
            m_refusePublicKeyForModule = refusePublicKeyForModule;
        }

        protected override void Dispose(bool disposing)
        {
            try
            {
                if (m_p != null)
                    Finish();
            }
            finally
            {
                if (m_p != null)
                {
                    KillProcess();
                    m_p.Dispose();
                    m_p = null;
                    m_copier = null;
                    m_stderr = null;
                }

                base.Dispose(disposing);
            }
        }

        /// <summary>
        /// Closes the wrapped stream and waits for GPG and the copy to finish
        /// </summary>
        private void Finish()
        {
            // The process, the copy and the error output are set and cleared together
            if (m_p is not { } p || m_copier is not { } copier || m_stderr is not { } stderr)
                return;

            Exception? failure = null;
            try
            {
                m_basestream.Close();
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            // GPG only finishes after it has seen the end of the input, which can take a long time for a large volume,
            // so there is no time limit here. The copy ends when GPG closes its end of the pipe, or when it fails.
            try
            {
                copier.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure ??= ex;
            }

            // If the copy failed, GPG may be blocked writing output that nobody reads
            if (failure != null)
                KillProcess();

            p.WaitForExit();

            var report = stderr.GetAwaiter().GetResult();
            var errmsg = RemoveStatusLines(report);
            // The messages of GPG are translated, but a failed decryption always exits with a code other than 0.
            // A GPG that was stopped because the copy failed exits that way too, and then the copy error is reported
            if (errmsg.Contains("decryption failed:") || (m_decrypting && failure == null && p.ExitCode != 0))
                throw new System.Security.Cryptography.CryptographicException(Strings.GPGStreamWrapper.DecryptionError(GPGEncryption.AddPinentryHint(errmsg)));

            if (failure != null)
                ExceptionDispatchInfo.Capture(failure).Throw();

            if (m_decrypting)
                VerifyDecrypted(report, m_refusePublicKeyForModule);
        }

        /// <summary>
        /// Checks that all the output came out of a decrypted message. GPG passes data through that is not
        /// encrypted, also when it is placed next to an encrypted message, and exits with 0.
        /// </summary>
        /// <param name="report">The error output of GPG, with the status lines</param>
        /// <param name="refusePublicKeyForModule">The encryption module of the backup, if a file encrypted to a public key is refused; otherwise null</param>
        private static void VerifyDecrypted(string report, string? refusePublicKeyForModule)
        {
            var decrypting = false;
            var decrypted = false;
            var unprotected = false;
            var publicKey = false;

            foreach (var line in report.Split('\n'))
            {
                if (!line.StartsWith(STATUS_PREFIX, StringComparison.Ordinal))
                    continue;

                switch (line[STATUS_PREFIX.Length..].Split(' ', 2)[0].Trim())
                {
                    case "BEGIN_DECRYPTION":
                        decrypting = true;
                        break;
                    case "END_DECRYPTION":
                        decrypting = false;
                        break;
                    case "DECRYPTION_OKAY":
                        decrypted = true;
                        break;
                    case "PLAINTEXT":
                        unprotected |= !decrypting;
                        break;
                    case "ENC_TO":
                        publicKey = true;
                        break;
                }
            }

            if (!decrypted || unprotected)
                throw new System.Security.Cryptography.CryptographicException(Strings.GPGStreamWrapper.NotEncrypted);
            if (publicKey && refusePublicKeyForModule != null)
                throw new System.Security.Cryptography.CryptographicException(Strings.GPGStreamWrapper.UnexpectedPublicKey(refusePublicKeyForModule));
        }

        /// <summary>
        /// Removes the lines GPG writes because of --status-fd, so the messages can be shown
        /// </summary>
        /// <param name="report">The error output of GPG</param>
        /// <returns>The error output without the status lines</returns>
        internal static string RemoveStatusLines(string report)
            => string.Join('\n', report.Split('\n').Where(x => !x.StartsWith(STATUS_PREFIX, StringComparison.Ordinal)));

        /// <summary>
        /// Stops the GPG process if it is still running
        /// </summary>
        private void KillProcess()
        {
            try
            {
                if (m_p is { HasExited: false } p)
                    p.Kill(true);
            }
            catch
            {
            }
        }
    }
}
