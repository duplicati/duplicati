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
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Duplicati.Library.Main.Operation.Restore
{
    /// <summary>
    /// Class for keeping track of the maximum processing time of a block
    /// request making a roundtrip to/from the BlockManager.
    ///
    /// The times are not Interlocked as reads and writes are atomic for int
    /// types and exact accuracy is not required.
    ///
    /// https://learn.microsoft.com/en-us/dotnet/csharp/language-reference/language-specification/variables#96-atomicity-of-variable-references
    ///
    /// The worst case is that the reads are stale by one update, which is
    /// acceptable for this use case. The same applies to the MaxProcessingTime
    /// property, which means that the BlockManager may use a slightly stale
    /// value when checking for timeouts, which is also acceptable.
    ///
    /// Each restore operation has its own instance, so restores that run at
    /// the same time do not change each other's threshold.
    /// </summary>
    /// <param name="initialThreshold">Initial threshold (in milliseconds) for detecting deadlocks.</param>
    internal class DeadlockTimer(int initialThreshold)
    {
        /// <summary>
        /// Maximum processing time (in milliseconds) recorded for any block
        /// request. Starts at the initial threshold.
        /// </summary>
        public int MaxProcessingTime = initialThreshold;
    }
}