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
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Utility")]
public class TotpTests
{
    /// <summary>
    /// The key "12345678901234567890" of the test vectors, as base32
    /// </summary>
    private const string RfcKey = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    // The SHA-1 test vectors of RFC 6238, appendix B. They have 8 digits; a code with
    // 6 digits is the end of the same number
    [TestCase(59L, "94287082")]
    [TestCase(1111111109L, "07081804")]
    [TestCase(1111111111L, "14050471")]
    [TestCase(1234567890L, "89005924")]
    [TestCase(2000000000L, "69279037")]
    [TestCase(20000000000L, "65353130")]
    public void MatchesTheRfcTestVectors(long unixTime, string code)
        => Assert.That(Totp.Compute(RfcKey, DateTimeOffset.FromUnixTimeSeconds(unixTime)), Is.EqualTo(code[2..]));

    [TestCase("gezdgnbvgy3tqojqgezdgnbvgy3tqojq", TestName = "LowerCaseKey")]
    [TestCase(RfcKey + "======", TestName = "PaddedKey")]
    [TestCase("gezd gnbv gy3t qojq gezd gnbv gy3t qojq", TestName = "SpacedKey")]
    [TestCase("GEZD-GNBV-GY3T-QOJQ-GEZD-GNBV-GY3T-QOJQ====", TestName = "DashedAndPaddedKey")]
    public void AcceptsTheSameKeyInAnotherForm(string key)
        => Assert.That(Totp.Compute(key, DateTimeOffset.FromUnixTimeSeconds(59)), Is.EqualTo("287082"));

    // The code was computed with Otp.NET, which the MEGA backend used before. The length of the
    // key is not a multiple of 8 characters, and the code starts with zeros
    [Test]
    public void MatchesOtpNet()
        => Assert.That(Totp.Compute("JBSWY3DPEHPK3PXPABC", new DateTimeOffset(2026, 12, 26, 1, 2, 3, TimeSpan.Zero)), Is.EqualTo("006845"));

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("====")]
    [TestCase("GEZD1")]
    [TestCase("not base32 1890")]
    public void RejectsAnInvalidKey(string key)
        => Assert.That(() => Totp.Compute(key, DateTimeOffset.UnixEpoch), Throws.TypeOf<FormatException>());
}
