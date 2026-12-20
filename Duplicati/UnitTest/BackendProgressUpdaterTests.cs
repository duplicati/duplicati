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
        /// A rewound upload stream reports a lower progress; the speed must not turn negative (#8449).
        /// </summary>
        [Test]
        public void RewoundTransferDoesNotReportNegativeSpeed()
        {
            var updater = new BackendProgressUpdater();
            updater.StartAction(BackendActionType.Put, "file.zip", 1000);
            updater.UpdateProgress("file.zip", 1000);

            // The progress is kept per second, so the rewind must land in a later second
            var second = System.DateTime.UtcNow.Second;
            while (System.DateTime.UtcNow.Second == second)
                Thread.Sleep(50);
            updater.UpdateProgress("file.zip", 10);

            var transfer = updater.GetActiveTransfers().Single();
            Assert.AreEqual(10, transfer.Progress);
            Assert.That(transfer.BytesPerSecond, Is.GreaterThanOrEqualTo(-1), "the speed is unknown, not negative");
        }
    }
}
