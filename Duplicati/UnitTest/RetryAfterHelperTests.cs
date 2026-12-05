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
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A wait for a Retry-After could end a little before the time it waited for: the delay is
/// counted in whole milliseconds and by another clock than the time it is compared with. The
/// helper then still held requests back right after the wait, and a Jottacloud upload, which
/// allocates again while it is held back, allocated over and over until the time had passed.
/// </summary>
public class RetryAfterHelperTests
{
    [Test]
    [Category("Utility")]
    public async Task AWaitEndsOnlyWhenTheRetryAfterHasPassed_Async()
    {
        var helper = RetryAfterHelper.CreateOrGetRetryAfterHelper("https://retry-after-test/" + Guid.NewGuid().ToString("N"));

        // Fractions of a millisecond are what the whole milliseconds of the delay leave out
        for (var i = 0; i < 50; i++)
        {
            helper.SetRetryAfter(new RetryConditionHeaderValue(TimeSpan.FromTicks(TimeSpan.TicksPerMillisecond * (1 + i % 5) + 9000)));
            await helper.WaitForRetryAfterAsync(CancellationToken.None);

            Assert.That(helper.IsHoldingBack, Is.False, $"Still held back after wait {i}");
        }
    }
}
