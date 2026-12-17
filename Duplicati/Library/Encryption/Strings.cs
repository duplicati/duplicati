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

using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.Encryption.Strings
{
    internal static class AESEncryption
    {
        public static string Description_v2 { get { return LC.L(@"This module encrypts all files in the same way that AESCrypt does, using 256 bit AES encryption."); } }
        public static string DisplayName { get { return LC.L(@"AES-256 encryption, built in"); } }
        public static string EmptyKeyError { get { return LC.L(@"Empty passphrase not allowed"); } }
        public static string AessetthreadlevelLong { get { return LC.L(@"Use this option to set the thread level allowed for AES crypt operations."); } }
        public static string AessetthreadlevelShort { get { return LC.L(@"Set thread level utilized for crypting"); } }
        public static string AessetthreadlevelDeprecated { get { return LC.L(@"The option --{0} is no longer used and has been deprecated.", "aes-set-threadlevel"); } }
        public static string AesversionShort { get { return LC.L(@"Set the AES file format version"); } }
        public static string AesversionLong { get { return LC.L(@"Use this option to set the AES encryption file format version."); } }
        public static string Aesv3iterationsShort { get { return LC.L(@"Set the number of iterations used for AES v3 key derivation"); } }
        public static string Aesv3iterationsLong { get { return LC.L(@"Use this option to set the number of iterations used for AES v3 encryption. The default is using the library default."); } }
        public static string AesminimalheaderShort { get { return LC.L(@"Use minimal header for AES encryption"); } }
        public static string AesminimalheaderLong { get { return LC.L(@"Use this option to use a minimal header for AES encryption. This will reduce the size of the encrypted file, but will remove some additional metadata that is normally stored in the header."); } }
    }
    internal static class EncryptionBase
    {
        public static string DecryptionError(string message) { return LC.L(@"Failed to decrypt data (invalid passphrase?): {0}", message); }
    }
    internal static class GPGEncryption
    {
        public static string Description { get { return LC.L(@"The GPG encryption module uses the GNU Privacy Guard program to encrypt and decrypt files. It requires that the gpg executable is available on the system. On Windows it is assumed that this is in the default installation folder under program files, under Linux and OSX it is assumed that the program is available via the PATH environment variable. It is possible to supply the path to GPG using the option --{0}.", "gpg-program-path"); } }
        public static string DisplayName { get { return LC.L(@"GNU Privacy Guard, external"); } }
        public static string GpgencryptiondecryptionswitchesLong { get { return LC.L(@"Use this switch to specify any extra options to GPG. You cannot specify the --passphrase-fd option here. The --decrypt option is always specified. Use --pinentry-mode loopback to unlock a private key with the passphrase of the backup."); } }
        public static string GpgencryptiondecryptionswitchesShort { get { return LC.L(@"Extra GPG commandline options for decryption"); } }
        public static string GpgencryptionencryptionswitchesLong { get { return LC.L(@"Use this switch to specify any extra options to GPG. You cannot specify the --passphrase-fd option here. The --encrypt option is always specified."); } }
        public static string GpgencryptionencryptionswitchesShort { get { return LC.L(@"Extra GPG commandline options for encryption"); } }
        public static string PinentryHint(string message, string decryptionpassphraseoption, string decryptionswitchesoption) { return LC.L(@"{0}
GPG could not ask for the passphrase of the private key. Give it with --{1}. If it is also the passphrase of the backup, setting --{2} to ""--pinentry-mode loopback"" is enough, so GPG uses that.", message, decryptionpassphraseoption, decryptionswitchesoption); }
        public static string GpgdecryptionpassphraseShort { get { return LC.L(@"The passphrase of the private key"); } }
        public static string GpgdecryptionpassphraseLong(string loopbackoption) { return LC.L(@"Use this option to give GPG the passphrase of the private key that decrypts the files, when the files are encrypted to a public key. It is only used to decrypt, so the passphrase of the backup, which the local database checks, stays the same, and a backup can be repaired or recreated without changing it. The option also passes {0} to GPG, so GPG takes the passphrase instead of asking for it.", loopbackoption); }
        public static string GPGExecuteError(string? program, string args, string message) { return LC.L(@"Failed to execute GPG with ""{0} {1}"": {2}", program, args, message); }
        public static string GpgprogrampathLong { get { return LC.L(@"The path to the GNU Privacy Guard program. If not supplied, {AppName} will search for ""gpg2"" and ""gpg"" on the system."); } }
        public static string GpgprogrampathShort { get { return LC.L(@"The path to GnuPG"); } }
        public static string GpgencryptionenablearmorLong { get { return LC.L(@"Use this option to supply the --armor option to GPG. The files will be larger but can be sent as pure text files."); } }
        public static string GpgencryptionenablearmorShort { get { return LC.L(@"Use GPG Armor"); } }
        public static string GpgencryptiondecryptioncommandLong { get { return LC.L(@"Override the GPG command supplied for decryption."); } }
        public static string GpgencryptiondecryptioncommandShort { get { return LC.L(@"The GPG decryption command"); } }
        public static string GpgencryptionencryptioncommandLong(string commandname, string optionvalue) { return LC.L(@"Override the default GPG encryption command ""{0}"". Normal usage is to request asymetric encryption with the setting {1}.", commandname, optionvalue); }
        public static string GpgencryptionencryptioncommandShort { get { return LC.L(@"The GPG encryption command"); } }
        public static string GpgencryptioncipheralgoLong(string gpgoption, string switchesoption) { return LC.L(@"Use this option to choose the cipher GPG encrypts with, by passing {0} to GPG. If not set, GPG uses its own default. Decryption does not need it, as GPG reads the cipher from the file. A {0} given in --{1} takes precedence.", gpgoption, switchesoption); }
        public static string GpgencryptioncipheralgoShort { get { return LC.L(@"The GPG cipher algorithm"); } }
        public static string GpgencryptionrecipientLong(string recipientoption, string encryptcommand, string commandoption, string decryptionswitchesoption) { return LC.L(@"Use this option to encrypt to the public key of this user ID, key ID or fingerprint, by passing {0} and {1} to GPG instead of encrypting with the passphrase. The key must be in the GPG keyring and trusted. Only the private key can decrypt the files. GPG asks its agent to unlock it, or uses the passphrase if --{3} has --pinentry-mode loopback. A command given in --{2} takes precedence over {1}.", recipientoption, encryptcommand, commandoption, decryptionswitchesoption); }
        public static string GpgencryptionrecipientShort { get { return LC.L(@"The GPG recipient to encrypt to"); } }
    }
    internal static class GPGStreamWrapper
    {
        public static string DecryptionError(string message) { return LC.L(@"Decryption failed: {0}", message); }
        public static string NotEncrypted { get { return LC.L(@"GPG did not report that it decrypted the data, so the file is not encrypted, or has data that is not encrypted. It is not used, as anyone could have made it"); } }
        public static string UnexpectedPublicKey(string encryptionmodule) { return LC.L(@"The file is encrypted to a public key, but the backup uses the encryption module {0}. It is not used, as anyone with the public key could have made it. If the backup has such files, set --encryption-module=gpg to read them", encryptionmodule); }
        public static string GPGFlushError { get { return LC.L(@"Failure while invoking GnuPG, program won't flush output"); } }
        public static string GPGTerminateError { get { return LC.L(@"Failure while invoking GnuPG, program won't terminate"); } }
    }
    internal static class EncryptedFieldHelper
    {
        public static string KeyTooShortError { get { return LC.L(@"Key must be at least 8 characters long"); } }
        public static string KeyEmptyError { get { return LC.L(@"Key must not be empty"); } }
        public static string KeyBlacklistedError { get { return LC.L(@"Refusing to encrypt with blacklisted key"); } }
    }
}
