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
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using WindowsDisk = Duplicati.Library.SourceProvider.DiskImage.Disk.Windows;

#nullable enable

namespace Duplicati.UnitTest.DiskImage.UnitTests;

/// <summary>
/// Tests of the Windows raw disk that need no disk and no administrator rights
/// </summary>
[TestFixture]
[Category("DiskImageUnit")]
[Platform("Win")]
[SupportedOSPlatform("windows")]
public class WindowsRawDiskTests
{
    // A file opens like a device, but does not answer when asked for its geometry
    [Test]
    public async Task InitializeReportsADeviceThatDoesNotGiveItsSize()
    {
        var path = Path.Combine(TestContext.CurrentContext.WorkDirectory, $"not-a-disk-{Guid.NewGuid():N}.bin");
        File.WriteAllBytes(path, new byte[4096]);
        try
        {
            using var disk = new WindowsDisk(path);
            var error = await disk.InitializeAsync(CancellationToken.None);

            Assert.That(error, Is.Not.Null.And.Not.Empty, "The disk was taken into use without a size");
            Assert.That(() => disk.ReadBytesAsync(0, new byte[512], CancellationToken.None), Throws.InvalidOperationException);
        }
        finally
        {
            File.Delete(path);
        }
    }
}
