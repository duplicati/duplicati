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
using System.IO;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using Duplicati.Library.Main.Operation.Backup;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A path that goes away after its folder was listed is left out, and does not stop the backup
/// </summary>
public class VanishedPathMetadataTests
{
    /// <summary>
    /// An entry of a path that is gone: looking at it fails
    /// </summary>
    private sealed class VanishedEntry(Exception? failure) : ISourceProviderEntry
    {
        public bool IsFolder => false;
        public bool IsMetaEntry => false;
        public bool IsRootEntry => false;
        public DateTime CreatedUtc => throw Failure();
        public DateTime LastModificationUtc => throw Failure();
        public string Path => "/source/folder/gone";
        public long Size => throw Failure();
        public bool IsSymlink => failure == null ? false : throw failure;
        public string? SymlinkTarget => failure == null ? null : throw failure;
        public FileAttributes Attributes => failure == null ? FileAttributes.Normal : throw failure;
        public bool IsSpecialFile => false;
        public bool IsCharacterDevice => false;
        public bool IsAlternateStream => false;
        public string? HardlinkTargetId => null;

        private Exception Failure() => failure ?? new InvalidOperationException();

        public Task<Stream> OpenRead(CancellationToken cancellationToken)
            => throw Failure();

        public Task<Dictionary<string, string?>> GetMinorMetadata(CancellationToken cancellationToken)
            => throw Failure();

        public Task<bool> FileExists(string filename, CancellationToken cancellationToken)
            => throw Failure();

        public IAsyncEnumerable<ISourceProviderEntry> Enumerate(CancellationToken cancellationToken)
            => throw Failure();
    }

    /// <summary>
    /// Runs the step that handles links and folders. The database and the channel are only
    /// used for an entry that is stored, so none is given
    /// </summary>
    private static Task<bool> ProcessAsync(Exception? failure)
        => MetadataPreProcess.ProcessMetadataAsync(
            new VanishedEntry(failure),
            FileAttributes.Normal,
            new DateTime(0, DateTimeKind.Utc),
            new Options(new Dictionary<string, string?>()),
            null!, null!, null!,
            CancellationToken.None);

    /// <summary>
    /// The failures seen for a file and for a link that went away during a backup of /proc
    /// </summary>
    private static IEnumerable<Exception> Failures()
    {
        yield return new FileNotFoundException("Could not find file '/source/folder/gone'.");
        yield return new DirectoryNotFoundException("Could not find a part of the path '/source/folder/gone'.");
        yield return new FileLoadException("Unable to get symlink for \"/source/folder/gone\", error: ENOENT (2)");
        yield return new UnauthorizedAccessException("Access to the path '/source/folder/gone' is denied.");
    }

    [Test]
    [Category("Targeted")]
    [TestCaseSource(nameof(Failures))]
    public async Task APathThatCannotBeExaminedIsLeftOut(Exception failure)
        => Assert.That(await ProcessAsync(failure), Is.False, "The path is not passed on, and the failure does not stop the backup");

    [Test]
    [Category("Targeted")]
    public async Task AFileThatCanBeExaminedIsPassedOn()
        => Assert.That(await ProcessAsync(null), Is.True);

    /// <summary>
    /// The failure to read a link that went away tells that the path is gone, so it is
    /// reported as any other path that is not found
    /// </summary>
    [Test]
    [Category("Targeted")]
    [Platform("Linux,MacOsX")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macOS")]
    public void ALinkThatWentAwayIsReportedAsNotFound()
    {
        var gone = System.IO.Path.Combine(System.IO.Path.GetTempPath(), Guid.NewGuid().ToString("N"), "gone");
        var failure = Assert.Catch(() => PosixFile.GetSymlinkTarget(new PathString(gone)));

        Assert.That(failure.IsPathNotFoundException(), Is.True, failure.ToString());
    }
}
