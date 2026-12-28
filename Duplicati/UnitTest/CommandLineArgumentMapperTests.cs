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


using System.Collections.Generic;
using Duplicati.Library.Utility;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the extended options accept the same values as the other options
/// </summary>
[TestFixture]
[Category("Utility")]
public class CommandLineArgumentMapperTests
{
    private class Settings
    {
        public bool Flag { get; set; }
        public bool? Optional { get; set; }
    }

    [TestCase(null, true)]
    [TestCase("", true)]
    [TestCase("true", true)]
    [TestCase("1", true)]
    [TestCase("yes", true)]
    [TestCase("on", true)]
    [TestCase("false", false)]
    [TestCase("0", false)]
    [TestCase("off", false)]
    public void BooleanValues(string? value, bool expected)
    {
        var settings = CommandLineArgumentMapper.ApplyArguments(
            new Settings { Flag = !expected },
            new Dictionary<string, string?> { ["x-flag"] = value, ["x-optional"] = value }, "x-");

        Assert.That(settings.Flag, Is.EqualTo(expected));
        Assert.That(settings.Optional, Is.EqualTo(expected));
    }

    [Test]
    public void MissingOptionsKeepTheDefault()
    {
        var settings = CommandLineArgumentMapper.ApplyArguments(new Settings { Flag = true }, new Dictionary<string, string?>());
        Assert.That(settings.Flag, Is.True);
        Assert.That(settings.Optional, Is.Null);
    }
}
