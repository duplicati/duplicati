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


using System.Collections.Generic;
using System.IO;
using Duplicati.Library.Interface;

namespace Duplicati.CommandLine.RecoveryTool
{
    /// <summary>
    /// Loads the compression and encryption modules, and fails with a message when one is not loaded
    /// </summary>
    internal static class ModuleHelper
    {
        /// <summary>
        /// Gets the compression module for the file extension
        /// </summary>
        /// <param name="module">The file extension of the compression module</param>
        /// <param name="stream">The stream to read or write</param>
        /// <param name="mode">The archive mode</param>
        /// <param name="options">The options</param>
        /// <returns>The compression module</returns>
        /// <exception cref="UserInformationException">No compression module is loaded for the extension</exception>
        public static ICompression GetCompressionModule(string module, Stream stream, ArchiveMode mode, Dictionary<string, string?> options)
            => Library.DynamicLoader.CompressionLoader.GetModule(module, stream, mode, options)
                ?? throw new UserInformationException($"The compression module \"{module}\" is not loaded", "RecoveryToolCompressionModuleNotLoaded");

        /// <summary>
        /// Gets the encryption module for the file extension
        /// </summary>
        /// <param name="module">The file extension of the encryption module</param>
        /// <param name="passphrase">The passphrase</param>
        /// <param name="options">The options</param>
        /// <returns>The encryption module</returns>
        /// <exception cref="UserInformationException">No encryption module is loaded for the extension</exception>
        public static IEncryption GetEncryptionModule(string? module, string? passphrase, Dictionary<string, string?> options)
            => Library.DynamicLoader.EncryptionLoader.GetModule(module, passphrase, options)
                ?? throw new UserInformationException($"The encryption module \"{module}\" is not loaded", "RecoveryToolEncryptionModuleNotLoaded");
    }
}
