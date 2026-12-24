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

using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.CommandLine.BackendTester;
using Duplicati.StreamUtil;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    /// <summary>
    /// Tests the stream the backend tester uses to report if a backend reads the source more than once
    /// </summary>
    [TestFixture]
    [Category("BackendTesterVerification")]
    public class BackendTesterReadTrackingTests
    {
        /// <summary>
        /// Wraps the data the same way as the backend tester does for an upload
        /// </summary>
        private static ReadTrackingStream Wrap(byte[] data)
            => new ReadTrackingStream(new ThrottleEnabledStream(new TimeoutObservingStream(new MemoryStream(data)), new ThrottleManager()));

        [Test]
        public async Task ASinglePassIsReadOnce()
        {
            var data = new byte[100 * 1024];
            using var stream = Wrap(data);
            await stream.CopyToAsync(Stream.Null, CancellationToken.None);

            Assert.AreEqual(data.Length, stream.BytesRead);
            Assert.AreEqual(0, stream.Rewinds);
            Assert.AreEqual("read once", ReadTrackingStream.Describe(data.Length, stream.BytesRead, stream.Rewinds));
        }

        [Test]
        public async Task AHashPassBeforeTheUploadIsReadTwice([Values(false, true)] bool useSeek)
        {
            var data = new byte[100 * 1024];
            using var stream = Wrap(data);
            Assert.IsTrue(stream.CanSeek, "a reader only rewinds a stream that can seek");

            // The hash pass is read synchronously and the upload asynchronously, as the AWS SDK does it
            stream.CopyTo(Stream.Null);
            if (useSeek)
                stream.Seek(0, SeekOrigin.Begin);
            else
                stream.Position = 0;
            await stream.CopyToAsync(Stream.Null, CancellationToken.None);

            Assert.AreEqual(2 * data.Length, stream.BytesRead);
            Assert.AreEqual(1, stream.Rewinds);
            Assert.AreEqual("read 2.0 times (204800 of 102400 bytes read, 1 rewind(s))", ReadTrackingStream.Describe(data.Length, stream.BytesRead, stream.Rewinds));
        }

        [Test]
        public void AForwardSeekIsNotARewind()
        {
            using var stream = Wrap(new byte[1024]);
            stream.Seek(512, SeekOrigin.Begin);
            stream.Position = 1024;

            Assert.AreEqual(0, stream.Rewinds);
        }

        [Test]
        public void ARetriedChunkIsNotReportedAsAFullPass()
        {
            Assert.AreEqual("read 1.25 times (1250 of 1000 bytes read, 1 rewind(s))", ReadTrackingStream.Describe(1000, 1250, 1));
            Assert.AreEqual("not read to the end (500 of 1000 bytes read, 0 rewind(s))", ReadTrackingStream.Describe(1000, 500, 0));
            Assert.AreEqual("read once (0 of 0 bytes read, 1 rewind(s))", ReadTrackingStream.Describe(0, 0, 1));
        }
    }
}
