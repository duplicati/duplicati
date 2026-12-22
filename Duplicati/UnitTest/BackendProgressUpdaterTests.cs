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


using System.Linq;
using System.Threading;
using Duplicati.Library.Main;
using NUnit.Framework;
using Assert = NUnit.Framework.Legacy.ClassicAssert;

namespace Duplicati.UnitTest
{
    [TestFixture]
    public class BackendProgressUpdaterTests
    {
        /// <summary>
        /// A rewound upload stream reports a lower progress. The speed is then unknown until there is
        /// progress to measure from the new position, and not calculated from before the rewind (#8449).
        /// </summary>
        [Test]
        public void SpeedIsUnknownRightAfterAPartialRewind()
        {
            var updater = new BackendProgressUpdater();
            updater.StartAction(BackendActionType.Put, "file.zip", 8);
            updater.UpdateProgress("file.zip", 0);
            WaitForNextSecond();
            updater.UpdateProgress("file.zip", 6);
            WaitForNextSecond();

            // Still ahead of the start, so a speed measured from there would be positive
            updater.UpdateProgress("file.zip", 3);

            var transfer = updater.GetActiveTransfers().Single();
            Assert.AreEqual(3, transfer.Progress);
            Assert.AreEqual(-1, transfer.BytesPerSecond, "the speed is unknown");
        }

        /// <summary>
        /// The progress is kept per second, so an update only adds to the history in a later second
        /// </summary>
        private static void WaitForNextSecond()
        {
            var second = System.DateTime.UtcNow.Second;
            while (System.DateTime.UtcNow.Second == second)
                Thread.Sleep(50);
        }
    }
}
