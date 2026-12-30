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
using Duplicati.Library.Backend.Mega;
using Duplicati.Library.Interface;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Utility")]
public class MegaTwoFactorKeyTests
{
    private static MegaBackend Create(string? twoFactorKey)
        => new MegaBackend("mega://folder", new Dictionary<string, string?>
        {
            ["auth-username"] = "user",
            ["auth-password"] = "password",
            ["auth-two-factor-key"] = twoFactorKey,
        });

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("GEZD1")]
    [TestCase("not a key!")]
    public void InvalidKeyIsReportedToTheUser(string key)
    {
        var ex = Assert.Throws<UserInformationException>(() => Create(key));
        Assert.That(ex!.HelpID, Is.EqualTo("MegaInvalidTwoFactorKey"));
    }

    [TestCase(null)]
    [TestCase("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ")]
    [TestCase("gezd gnbv gy3t qojq gezd gnbv gy3t qojq")]
    public void ValidOrMissingKeyIsAccepted(string? key)
        => Assert.DoesNotThrow(() => Create(key).Dispose());
}
