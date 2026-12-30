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

using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// The name of a remote file can come from the local database or from another storage, so the
    /// file destination only reads, writes, deletes and renames files inside its own folder.
    /// </summary>
    [TestFixture]
    public class FileBackendContainmentTests : BasicSetupHelper
    {
        private static readonly byte[] OutsideContent = [1, 2, 3];
        private static readonly byte[] NewContent = [9, 9];

        /// <summary>
        /// The names of a file next to the destination folder. The first is accepted as the name of a volume.
        /// </summary>
        private IEnumerable<string> OutsideNames(string outsideFile)
        {
            yield return "../" + Path.GetFileName(outsideFile);
            yield return "sub/../../" + Path.GetFileName(outsideFile);
            yield return outsideFile;
            if (Path.DirectorySeparatorChar == '\\')
                yield return "..\\" + Path.GetFileName(outsideFile);
        }

        [Test]
        public void FileOperationsStayInsideTheDestinationFolder()
        {
            var outsideFile = Path.Combine(BASEFOLDER, "outside-20260101T000000Z.dlist.zip");
            File.WriteAllBytes(outsideFile, OutsideContent);
            File.WriteAllBytes(Path.Combine(TARGETFOLDER, "inside.bin"), NewContent);
            var localFile = Path.Combine(BASEFOLDER, "local.bin");

            try
            {
                Assert.That(Library.Main.Volumes.VolumeBase.ParseFilename("../" + Path.GetFileName(outsideFile)), Is.Not.Null, "The name should be a volume name, so only the destination stops it");

                using var backend = new Library.Backend.File("file://" + TARGETFOLDER, new Dictionary<string, string?>());
                foreach (var name in OutsideNames(outsideFile))
                {
                    File.WriteAllBytes(localFile, NewContent);

                    Assert.That(async () => await backend.PutAsync(name, localFile, CancellationToken.None), Throws.Exception, $"Put {name}");
                    Assert.That(async () => { using var ms = new MemoryStream(NewContent); await backend.PutAsync(name, ms, CancellationToken.None); }, Throws.Exception, $"Put stream {name}");
                    Assert.That(async () => await backend.GetAsync(name, localFile, CancellationToken.None), Throws.Exception, $"Get {name}");
                    Assert.That(async () => { using var ms = new MemoryStream(); await backend.GetAsync(name, ms, CancellationToken.None); }, Throws.Exception, $"Get stream {name}");
                    Assert.That(async () => await backend.GetFileInfoAsync(name, CancellationToken.None), Throws.Exception, $"GetFileInfo {name}");
                    Assert.That(async () => await backend.DeleteAsync(name, CancellationToken.None), Throws.Exception, $"Delete {name}");
                    Assert.That(async () => await backend.RenameAsync(name, "moved.bin", CancellationToken.None), Throws.Exception, $"Rename from {name}");
                    Assert.That(async () => await backend.RenameAsync("inside.bin", name, CancellationToken.None), Throws.Exception, $"Rename to {name}");

                    Assert.That(File.ReadAllBytes(outsideFile), Is.EqualTo(OutsideContent), $"The file outside the destination should be left alone: {name}");
                    Assert.That(File.ReadAllBytes(localFile), Is.EqualTo(NewContent), $"The file outside the destination should not be read: {name}");
                    Assert.That(File.Exists(Path.Combine(TARGETFOLDER, "inside.bin")), Is.True, $"The file in the destination should not be moved: {name}");
                    Assert.That(File.Exists(Path.Combine(TARGETFOLDER, "moved.bin")), Is.False, $"The file outside the destination should not be moved in: {name}");
                }

                Assert.That(async () => await backend.DeleteAsync("", CancellationToken.None), Throws.Exception);
            }
            finally
            {
                File.Delete(outsideFile);
                File.Delete(localFile);
            }
        }

        [Test]
        public async Task FilesInTheDestinationFolderAndBelowItAreStillReached()
        {
            Directory.CreateDirectory(Path.Combine(TARGETFOLDER, "sub"));
            using var backend = new Library.Backend.File("file://" + TARGETFOLDER, new Dictionary<string, string?>());

            foreach (var name in new[] { "volume..bin", "sub/volume.bin" })
            {
                using (var ms = new MemoryStream(NewContent))
                    await backend.PutAsync(name, ms, CancellationToken.None);
                Assert.That((await backend.GetFileInfoAsync(name, CancellationToken.None))?.Size, Is.EqualTo(NewContent.Length), name);

                using (var ms = new MemoryStream())
                {
                    await backend.GetAsync(name, ms, CancellationToken.None);
                    Assert.That(ms.ToArray(), Is.EqualTo(NewContent), name);
                }

                await backend.RenameAsync(name, name + ".renamed", CancellationToken.None);
                await backend.DeleteAsync(name + ".renamed", CancellationToken.None);
                Assert.That(File.Exists(Path.Combine(TARGETFOLDER, name + ".renamed")), Is.False, name);
            }
        }
    }
}
