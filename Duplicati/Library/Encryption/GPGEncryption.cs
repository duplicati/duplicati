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
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;

namespace Duplicati.Library.Encryption
{
    /// <summary>
    /// Implements a encryption/decryption with the GNU Privacy Guard (GPG)
    /// </summary>
    public class GPGEncryption : EncryptionBase
    {
        private static readonly string LOGTAG = Logging.Log.LogTagFromType<GPGEncryption>();

        #region Commandline option constants
        /// <summary>
        /// The commandline option supplied if armor should be enabled (--gpg-encryption-enable-armor)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_ENABLE_ARMOR = "gpg-encryption-enable-armor";
        /// <summary>
        /// The commandline option supplied if the encryption should have non-default switches (--gpg-encryption-switches)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_ENCRYPTION_OPTIONS = "gpg-encryption-switches";
        /// <summary>
        /// The commandline option supplied if the decryption should have non-default switches (--gpg-decryption-switches)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS = "gpg-decryption-switches";
        /// <summary>
        /// The commandline option supplied, indicating the path to the GPG program executable (--gpg-program-path)
        /// </summary>
        public const string COMMANDLINE_OPTIONS_PATH = "gpg-program-path";
        /// <summary>
        /// The commandline option that changes the default encryption command (--gpg-encryption-command)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND = "gpg-encryption-command";
        /// <summary>
        /// The commandline option that changes the default encryption command (--gpg-decryption-command)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_DECRYPTION_COMMAND = "gpg-decryption-command";
        /// <summary>
        /// The commandline option that selects the cipher used for encryption (--gpg-encryption-cipher-algo)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_CIPHER_ALGO = "gpg-encryption-cipher-algo";
        /// <summary>
        /// The commandline option that encrypts to a public key instead of the passphrase (--gpg-encryption-recipient)
        /// </summary>
        private const string COMMANDLINE_OPTIONS_RECIPIENT = "gpg-encryption-recipient";
        /// <summary>
        /// The commandline option that gives the passphrase of the private key for decryption only (--gpg-decryption-passphrase)
        /// </summary>
        public const string COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE = "gpg-decryption-passphrase";
        #endregion

        /// <summary>
        /// The ciphers GnuPG supports for symmetric encryption, as named by --cipher-algo
        /// </summary>
        private static readonly string[] GPG_CIPHER_ALGORITHMS = ["AES256", "AES192", "AES", "TWOFISH", "CAMELLIA256", "CAMELLIA192", "CAMELLIA128", "BLOWFISH", "CAST5", "3DES", "IDEA"];

        /// <summary>
        /// The commandline option that selects the cipher (--cipher-algo)
        /// </summary>
        private const string GPG_CIPHER_ALGO_OPTION = "--cipher-algo";

        /// <summary>
        /// The commandline option that names the key to encrypt to (--recipient)
        /// </summary>
        private const string GPG_RECIPIENT_OPTION = "--recipient";

        /// <summary>
        /// The command used to signal encryption to a public key (--encrypt)
        /// </summary>
        private const string GPG_ASYMMETRIC_ENCRYPTION_COMMAND = "--encrypt";

        /// <summary>
        /// Always present commandline options (--passphrase-fd 0)
        /// </summary>
        private const string GPG_COMMANDLINE_STANDARD_OPTIONS = "--batch --passphrase-fd 0";

        /// <summary>
        /// The options that are supplied as default when encrypting (default is empty)
        /// </summary>
        private const string GPG_ENCRYPTION_DEFAULT_OPTIONS = "";

        /// <summary>
        /// The options that are supplied as default when encrypting (default is empty)
        /// </summary>
        private const string GPG_DECRYPTION_DEFAULT_OPTIONS = "";

        /// <summary>
        /// The commandline option that specifies that armor is used (--armor)
        /// </summary>
        private const string GPG_ARMOR_OPTION = "--armor";

        /// <summary>
        /// The GPG option that makes GPG take the passphrase of a private key from Duplicati instead of asking for it
        /// </summary>
        private const string GPG_LOOPBACK_OPTION = "--pinentry-mode loopback";

        /// <summary>
        /// The GPG options that make GPG report what it did in a form that is not translated.
        /// GPG also "decrypts" a file that is not encrypted, and exits with 0, so the report is the only way to tell.
        /// The report shares the error output, so the messages that can repeat text from the file are turned off.
        /// </summary>
        private const string GPG_STATUS_OPTIONS = "--status-fd 2 --no-verbose";

        /// <summary>
        /// The option with the encryption module of the backup
        /// </summary>
        private const string ENCRYPTION_MODULE_OPTION = "encryption-module";

        /// <summary>
        /// The command used to signal encryption (--symmetric)
        /// </summary>
        private const string GPG_ENCRYPTION_COMMAND = "--symmetric";

        /// <summary>
        /// The command used to signal decryption (--decrypt)
        /// </summary>
        private const string GPG_DECRYPTION_COMMAND = "--decrypt";

        /// <summary>
        /// The PGP program to use, should be with absolute path
        /// </summary>
        private string? m_programpath { get; set; }

        /// <summary>
        /// Commandline switches for encryption
        /// </summary>
        private readonly string m_encryption_args = "";

        /// <summary>
        /// Commandline switches for decryption
        /// </summary>
        private readonly string m_decryption_args = "";

        /// <summary>
        /// The key used for cryptographic operations
        /// </summary>
        private string? m_key;

        /// <summary>
        /// The key used for decryption: the passphrase of the private key if one is given, else the same as <see cref="m_key"/>
        /// </summary>
        private string? m_decryptionKey;

        /// <summary>
        /// The encryption module of the backup, if it is not this one and nothing says that files
        /// are encrypted to a public key; otherwise null. Anyone can make a file for a public key,
        /// so it must not replace a file that needs the passphrase.
        /// </summary>
        private readonly string? m_refusePublicKeyForModule;

        /// <summary>
        /// Constructs a GPG instance for reading the interface values
        /// </summary>
        public GPGEncryption()
        {
        }

        /// <summary>
        /// Constructs a new GPG instance
        /// </summary>
        /// <param name="options">The options passed on the commandline</param>
        /// <param name="passphrase">The passphrase to be used for encryption</param>
        public GPGEncryption(string passphrase, Dictionary<string, string?> options)
        {
            m_key = passphrase;

            // The passphrase of the private key is only needed to decrypt. It is not the passphrase of the backup,
            // which the local database checks, so a backup can be recreated without changing that.
            var decryptionPassphrase = options.TryGetValue(COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE, out var dp) ? dp : null;
            m_decryptionKey = string.IsNullOrEmpty(decryptionPassphrase) ? passphrase : decryptionPassphrase;

            //NOTE: For reasons unknown, GPG commandline options are divided into "options" and "commands".
            //NOTE: The "options" must be placed before "commands" or it wont work!

            if (Utility.Utility.ParseBoolOption(options, COMMANDLINE_OPTIONS_ENABLE_ARMOR))
            {
                //--armor is an option
                m_encryption_args += GPG_ARMOR_OPTION;
                m_decryption_args += GPG_ARMOR_OPTION;
            }

            var encryptOptions = options.ContainsKey(COMMANDLINE_OPTIONS_ENCRYPTION_OPTIONS) ? options[COMMANDLINE_OPTIONS_ENCRYPTION_OPTIONS] : GPG_ENCRYPTION_DEFAULT_OPTIONS;
            // Only encryption needs the cipher, gpg reads it from the file when decrypting.
            // It goes before the switches, so a --cipher-algo given there still wins.
            var cipherAlgo = options.TryGetValue(COMMANDLINE_OPTIONS_CIPHER_ALGO, out var cipher) ? cipher?.Trim() : null;
            var cipherOption = string.IsNullOrEmpty(cipherAlgo) ? "" : GPG_CIPHER_ALGO_OPTION + " " + cipherAlgo + " ";
            // A recipient encrypts to that public key, unless the command is given explicitly.
            // It goes before the switches, so recipients given there are added to it.
            var recipient = options.TryGetValue(COMMANDLINE_OPTIONS_RECIPIENT, out var r) ? r?.Trim() : null;
            var recipientOption = string.IsNullOrEmpty(recipient) ? "" : GPG_RECIPIENT_OPTION + " \"" + recipient.Replace("\"", "\\\"") + "\" ";
            var encryptCmd = options.ContainsKey(COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND)
                ? options[COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND]
                : string.IsNullOrEmpty(recipient) ? GPG_ENCRYPTION_COMMAND : GPG_ASYMMETRIC_ENCRYPTION_COMMAND;
            m_encryption_args += " " + GPG_COMMANDLINE_STANDARD_OPTIONS + " " + recipientOption + cipherOption + encryptOptions + " " + encryptCmd;

            var decryptOptions = options.ContainsKey(COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS) ? options[COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS] : GPG_DECRYPTION_DEFAULT_OPTIONS;
            // GPG only takes the passphrase of a private key from Duplicati in loopback mode
            if (!string.IsNullOrEmpty(decryptionPassphrase) && !(decryptOptions ?? "").Contains("--pinentry-mode", StringComparison.Ordinal))
                decryptOptions = GPG_LOOPBACK_OPTION + " " + decryptOptions;
            var decryptCmd = options.ContainsKey(COMMANDLINE_OPTIONS_DECRYPTION_COMMAND) ? options[COMMANDLINE_OPTIONS_DECRYPTION_COMMAND] : GPG_DECRYPTION_COMMAND;
            m_decryption_args += " " + GPG_COMMANDLINE_STANDARD_OPTIONS + " " + decryptOptions + " " + GPG_STATUS_OPTIONS + " " + decryptCmd;

            string[] publicKeyOptions = [COMMANDLINE_OPTIONS_RECIPIENT, COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND, COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE, COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS, COMMANDLINE_OPTIONS_DECRYPTION_COMMAND];
            if (options.TryGetValue(ENCRYPTION_MODULE_OPTION, out var configuredModule)
                && !string.IsNullOrWhiteSpace(configuredModule)
                && !string.Equals(configuredModule, FilenameExtension, StringComparison.OrdinalIgnoreCase)
                && !publicKeyOptions.Any(x => !string.IsNullOrWhiteSpace(options.GetValueOrDefault(x))))
                m_refusePublicKeyForModule = configuredModule;

            if (options.TryGetValue(COMMANDLINE_OPTIONS_PATH, out var programPath) && programPath != null)
                m_programpath = Environment.ExpandEnvironmentVariables(programPath);
            else
                m_programpath = GetGpgProgramPath();

        }

        #region IEncryption Members

        public override string FilenameExtension { get { return "gpg"; } }
        public override string Description { get { return Strings.GPGEncryption.Description; } }
        public override string DisplayName { get { return Strings.GPGEncryption.DisplayName; } }
        protected override void Dispose(bool disposing) { m_key = null; m_decryptionKey = null; }

        public override Stream Encrypt(Stream input)
        {
            return this.Execute(m_encryption_args, input, true, PassphraseLine);
        }

        /// <summary>
        /// The passphrase as GPG reads it with --passphrase-fd: up to the end of the line, and a line ends with LF only.
        /// </summary>
        private string PassphraseLine => m_key + "\n";

        /// <summary>
        /// The passphrase GPG decrypts with, as GPG reads it with --passphrase-fd
        /// </summary>
        private string DecryptionPassphraseLine => m_decryptionKey + "\n";

        /// <summary>
        /// The passphrase as earlier versions gave it to GPG on Windows, where a line ended with CRLF, so GPG took the
        /// CR as part of the passphrase. A volume made that way only decrypts with it.
        /// </summary>
        private string EarlierWindowsPassphraseLine => m_decryptionKey + "\r\n";

        public override Stream Decrypt(Stream input)
        {
            // A stream that cannot be read again cannot be decrypted a second time
            if (!input.CanSeek)
                return this.Execute(m_decryption_args, input, false, DecryptionPassphraseLine);

            // A temporary file as the others: only the current user can read it, and it is deleted
            // when the caller disposes the stream
            var output = Utility.TempFileStream.Create();
            try
            {
                Decrypt(input, output);
                output.Position = 0;
                return output;
            }
            catch
            {
                output.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Decrypts with the passphrase, and when GPG fails, once more with the passphrase as earlier versions gave it
        /// on Windows, so the volumes made that way are still read, also on another system
        /// </summary>
        /// <param name="input">The encrypted data</param>
        /// <param name="output">Where the decrypted data goes</param>
        public override void Decrypt(Stream input, Stream output)
        {
            var inputStart = input.CanSeek ? input.Position : -1;
            var outputStart = output.CanSeek ? output.Position : -1;
            try
            {
                DecryptOnce(input, output, DecryptionPassphraseLine);
            }
            catch (System.Security.Cryptography.CryptographicException first) when (inputStart >= 0 && outputStart >= 0)
            {
                input.Position = inputStart;
                output.Position = outputStart;
                output.SetLength(outputStart);
                try
                {
                    DecryptOnce(input, output, EarlierWindowsPassphraseLine);
                    Logging.Log.WriteVerboseMessage(LOGTAG, "DecryptedWithEarlierWindowsPassphrase", "Decrypted with the passphrase as earlier versions gave it to GPG on Windows");
                }
                catch (System.Security.Cryptography.CryptographicException)
                {
                    throw new System.Security.Cryptography.CryptographicException(Strings.EncryptionBase.DecryptionError(first.Message), first);
                }
            }
            catch (System.Security.Cryptography.CryptographicException cex)
            {
                throw new System.Security.Cryptography.CryptographicException(Strings.EncryptionBase.DecryptionError(cex.Message), cex);
            }
        }

        /// <summary>
        /// Runs GPG once to decrypt the input into the output
        /// </summary>
        /// <param name="input">The encrypted data</param>
        /// <param name="output">Where the decrypted data goes</param>
        /// <param name="passphraseLine">The passphrase, as it is written to GPG</param>
        private void DecryptOnce(Stream input, Stream output, string passphraseLine)
        {
            using var cs = this.Execute(m_decryption_args, input, false, passphraseLine);
            Utility.Utility.CopyStream(cs, output, true);
        }

        public override IList<ICommandLineArgument> SupportedCommands
        {
            get
            {
                return new List<ICommandLineArgument>(new ICommandLineArgument[] {
                    new CommandLineArgument(COMMANDLINE_OPTIONS_ENABLE_ARMOR, CommandLineArgument.ArgumentType.Boolean, Strings.GPGEncryption.GpgencryptionenablearmorShort, Strings.GPGEncryption.GpgencryptionenablearmorLong, "false"),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND , CommandLineArgument.ArgumentType.String, Strings.GPGEncryption.GpgencryptionencryptioncommandShort, Strings.GPGEncryption.GpgencryptionencryptioncommandLong(GPG_ENCRYPTION_COMMAND, "--encrypt"), GPG_ENCRYPTION_COMMAND),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_DECRYPTION_COMMAND , CommandLineArgument.ArgumentType.String, Strings.GPGEncryption.GpgencryptiondecryptioncommandShort, Strings.GPGEncryption.GpgencryptiondecryptioncommandLong, GPG_DECRYPTION_COMMAND),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_RECIPIENT, CommandLineArgument.ArgumentType.String, Strings.GPGEncryption.GpgencryptionrecipientShort, Strings.GPGEncryption.GpgencryptionrecipientLong(GPG_RECIPIENT_OPTION, GPG_ASYMMETRIC_ENCRYPTION_COMMAND, COMMANDLINE_OPTIONS_ENCRYPTION_COMMAND, COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS)),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_ENCRYPTION_OPTIONS , CommandLineArgument.ArgumentType.String, Strings.GPGEncryption.GpgencryptionencryptionswitchesShort, Strings.GPGEncryption.GpgencryptionencryptionswitchesLong, GPG_ENCRYPTION_DEFAULT_OPTIONS),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_CIPHER_ALGO, CommandLineArgument.ArgumentType.Enumeration, Strings.GPGEncryption.GpgencryptioncipheralgoShort, Strings.GPGEncryption.GpgencryptioncipheralgoLong(GPG_CIPHER_ALGO_OPTION, COMMANDLINE_OPTIONS_ENCRYPTION_OPTIONS), null, null, GPG_CIPHER_ALGORITHMS),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS, CommandLineArgument.ArgumentType.String, Strings.GPGEncryption.GpgencryptiondecryptionswitchesShort, Strings.GPGEncryption.GpgencryptiondecryptionswitchesLong, GPG_DECRYPTION_DEFAULT_OPTIONS),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE, CommandLineArgument.ArgumentType.Password, Strings.GPGEncryption.GpgdecryptionpassphraseShort, Strings.GPGEncryption.GpgdecryptionpassphraseLong(GPG_LOOPBACK_OPTION)),
                    new CommandLineArgument(COMMANDLINE_OPTIONS_PATH, CommandLineArgument.ArgumentType.Path, Strings.GPGEncryption.GpgprogrampathShort, Strings.GPGEncryption.GpgprogrampathLong, GetGpgProgramPath()),
                });
            }
        }

        #endregion

        /// <summary>
        /// Internal helper that wraps GPG usage
        /// </summary>
        /// <param name="args">The commandline arguments</param>
        /// <param name="input">The input stream</param>
        /// <param name="encrypt">True to encrypt, false to decrypt</param>
        /// <param name="passphraseLine">The passphrase and the end of its line, as it is written to GPG</param>
        private Stream Execute(string args, Stream input, bool encrypt, string passphraseLine)
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                Arguments = args,
                CreateNoWindow = true,
                FileName = m_programpath,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden
            };

            // The passphrase goes to the input of gpg, but the switches may hold one too
            var shownArgs = HidePassphrase(args);
            Logging.Log.WriteProfilingMessage(LOGTAG, "GPGCommand", "Running GPG: {0} {1}", m_programpath, shownArgs);

#if DEBUG
            psi.CreateNoWindow = false;
            psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Normal;
            Console.Error.WriteLine("Running command: {0} {1}", m_programpath, shownArgs);
#endif

            System.Diagnostics.Process? p = null;
            Task<string> stderr;

            try
            {
                p = System.Diagnostics.Process.Start(psi) ?? throw new InvalidOperationException("The GPG process was not started");

                //Read the error output while GPG runs, or GPG stops when the pipe is full
                stderr = p.StandardError.ReadToEndAsync();

                // Not WriteLine: on Windows it ends the line with CRLF, and GPG takes the CR as part of the passphrase
                p.StandardInput.Write(passphraseLine);
                p.StandardInput.Flush();

                System.Threading.Thread.Sleep(1000);
                if (p.HasExited)
                    throw new Exception(encrypt ? stderr.GetAwaiter().GetResult() : AddPinentryHint(GPGStreamWrapper.RemoveStatusLines(stderr.GetAwaiter().GetResult())));
            }
            catch (Exception ex)
            {
                if (p != null)
                {
                    try
                    {
                        if (!p.HasExited)
                            p.Kill(true);
                    }
                    catch
                    {
                    }
                    p.Dispose();
                }

                Logging.Log.WriteErrorMessage(LOGTAG, "GPGEncryptFailure", ex, "Error occurred while encrypting with GPG:" + ex.Message);
                throw new Exception(Strings.GPGEncryption.GPGExecuteError(m_programpath, shownArgs, ex.Message), ex);
            }

            Task copier;
            if (encrypt)
            {
                //Prevent blocking of the output buffer
                copier = StartCopy(p.StandardOutput.BaseStream, input);

                return new GPGStreamWrapper(p, copier, stderr, p.StandardInput.BaseStream, false, null);
            }

            //Prevent blocking of the input buffer
            copier = StartCopy(input, p.StandardInput.BaseStream);

            return new GPGStreamWrapper(p, copier, stderr, p.StandardOutput.BaseStream, true, m_refusePublicKeyForModule);
        }

        /// <summary>
        /// Matches the errors of a decryption where GPG had no way to ask for the passphrase of the private key,
        /// because it runs in the background. The messages are translated, but these words are not.
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex PinentryError =
            new(@"pinentry|\bioctl\b", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

        /// <summary>
        /// Adds what to do to the error of a decryption, if GPG could not ask for the passphrase of the private key.
        /// GPG is not told to use the passphrase of the backup without being asked to, as it can be the
        /// wrong one, and a smart card locks itself after a few wrong ones.
        /// </summary>
        /// <param name="message">The error output of GPG</param>
        /// <returns>The message to show</returns>
        internal static string AddPinentryHint(string message)
            => PinentryError.IsMatch(message) ? Strings.GPGEncryption.PinentryHint(message.TrimEnd(), COMMANDLINE_OPTIONS_DECRYPTION_PASSPHRASE, COMMANDLINE_OPTIONS_DECRYPTION_OPTIONS) : message;

        /// <summary>
        /// Matches the value of a --passphrase switch, but not --passphrase-fd or --passphrase-file
        /// </summary>
        private static readonly System.Text.RegularExpressions.Regex PassphraseSwitch =
            new(@"(--passphrase)(=|\s+)(""[^""]*""|'[^']*'|\S+)", System.Text.RegularExpressions.RegexOptions.Compiled);

        /// <summary>
        /// Hides the value of a --passphrase switch in the arguments, so they can be shown
        /// </summary>
        /// <param name="args">The commandline arguments</param>
        /// <returns>The arguments with the passphrase replaced</returns>
        private static string HidePassphrase(string args)
            => PassphraseSwitch.Replace(args, "$1$2***");

        /// <summary>
        /// Copies the content of one stream into another on a thread of its own.
        /// A failure is kept in the returned task, so the stream wrapper can report it
        /// </summary>
        /// <param name="source">The stream to read from</param>
        /// <param name="target">The stream to write to, closed when the copy is done</param>
        private static Task StartCopy(Stream source, Stream target)
        {
            return Task.Factory.StartNew(() =>
            {
                Utility.Utility.CopyStream(source, target);
                target.Close();
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        /// <summary>
        /// Determines the path to the GPG program
        /// </summary>
        private static string? GetGpgProgramPath()
        {
            var gpgpath = GPGLocator.GetGpgExecutablePath();
            Log.WriteVerboseMessage("GetGpgProgramPath", "gpg", gpgpath ?? "");
            return gpgpath;
        }
    }
}
