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
using System.Linq;
using Duplicati.Library.Interface;
using Duplicati.Library.Main;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// --version selects the versions to list, restore or delete, so a value that is not understood
/// must be refused with a message, and not be read as something else
/// </summary>
[TestFixture]
public class VersionOptionTests
{
    private static long[]? Read(string? value)
        => new Options(new Dictionary<string, string?> { ["version"] = value }).Version;

    [Test]
    [Category("Targeted")]
    [TestCase("0", new long[] { 0 })]
    [TestCase("0,2-4,7", new long[] { 0, 2, 3, 4, 7 })]
    [TestCase("4-2", new long[] { 2, 3, 4 })]
    [TestCase(" 1 , 3 - 4 ", new long[] { 1, 3, 4 })]
    [TestCase("1,,2,", new long[] { 1, 2 })]
    [TestCase(",", new long[0])]
    [TestCase("", null)]
    [TestCase(null, null)]
    public void VersionsAndRangesAreRead(string? value, long[]? expected)
        => Assert.That(Read(value), Is.EqualTo(expected));

    [Test]
    [Category("Targeted")]
    [TestCase("0-")]
    [TestCase("-1")]
    [TestCase("-")]
    [TestCase("5x")]
    [TestCase("0,latest")]
    [TestCase("0-1-5")]
    [TestCase("1--2")]
    [TestCase("99999999999999999999")]
    public void AValueThatIsNotAVersionIsRefused(string value)
    {
        var ex = Assert.Throws<UserInformationException>(() => Read(value));
        Assert.That(ex!.HelpID, Is.EqualTo("InvalidVersion"));
        Assert.That(ex.Message, Does.Contain($"\"{value.Split(',').Last()}\""), "The message should show the part that is wrong");
    }

    [Test]
    [Category("Targeted")]
    [TestCase("0-9223372036854775807")]
    [TestCase("0-1000000")]
    [TestCase("0-599999,0-599999")]
    public void ARangeThatWouldFillTheMemoryIsRefused(string value)
        => Assert.That(Assert.Throws<UserInformationException>(() => Read(value))!.HelpID, Is.EqualTo("TooManyVersions"));

    [Test]
    [Category("Targeted")]
    public void ARangeCanGoPastTheOldestVersion()
        => Assert.That(Read("3-99999"), Has.Length.EqualTo(99997));
}
