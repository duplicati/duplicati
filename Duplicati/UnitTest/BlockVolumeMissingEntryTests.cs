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

#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Volumes;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Callers of the volume classes rely on how a missing entry and a missing compression module are reported:
/// a restore without a local database skips a blocklist that a volume does not hold, and an unknown
/// compression module is a mistake in the options, not a failure of the program.
/// </summary>
public class BlockVolumeMissingEntryTests
{
    [Test]
    [Category("Targeted")]
    public async Task ABlocklistThatTheVolumeDoesNotHoldIsReadAsNullAsync()
    {
        var options = new Options(new Dictionary<string, string?> { ["blocksize"] = "1mb" });
        var data = new byte[300];
        new Random(1).NextBytes(data);
        string hash, missingHash;
        using (var hasher = HashFactory.CreateHasher(options.BlockHashAlgorithm))
        {
            hash = Convert.ToBase64String(hasher.ComputeHash(data));
            missingHash = Convert.ToBase64String(hasher.ComputeHash(new byte[] { 1, 2, 3 }));
        }

        using var writer = new BlockVolumeWriter(options);
        await writer.AddBlockAsync(hash, data, 0, data.Length, CompressionHint.Default);
        writer.Close();

        using var reader = new BlockVolumeReader(options.CompressionModule, writer.LocalFilename, options);
        using (var found = reader.ReadBlocklistRaw(hash))
            Assert.That(found, Is.Not.Null, "The entry in the volume was not opened");

        // The direct restore logs a warning and goes on when it gets null here
        using (var missing = reader.ReadBlocklistRaw(missingHash))
            Assert.That(missing, Is.Null, "A missing entry must be reported as null, not as an exception");
    }

    [Test]
    [Category("Targeted")]
    public void AnUnknownCompressionModuleIsAUserError()
    {
        var options = new Options(new Dictionary<string, string?> { ["compression-module"] = "no-such-module" });

        var ex = Assert.Throws<UserInformationException>(() =>
        {
            using var writer = new BlockVolumeWriter(options);
        });
        Assert.That(ex!.HelpID, Is.EqualTo("UnsupportedCompressionModule"));
    }
}
