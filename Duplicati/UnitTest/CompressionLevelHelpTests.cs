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
using System.Text.RegularExpressions;
using Duplicati.Library.Compression.TarZstdCompression;
using Duplicati.Library.Compression.ZipCompression;
using Duplicati.Library.Interface;
using NUnit.Framework;

#nullable enable

namespace Duplicati.UnitTest;

/// <summary>
/// The help of --tgz-compression-level said that 9 gives the maximum compression, while the
/// option takes 0 to 3. The levels a help text names must be levels the option takes.
/// </summary>
[TestFixture]
[Category("Compression")]
public class CompressionLevelHelpTests
{
    private static readonly object[] Modules =
    [
        new object[] { new FileArchiveZip(), "zip-compression-level" },
        new object[] { new FileArchiveTarGzip(), "tgz-compression-level" },
        new object[] { new FileArchiveTarZstd(), "tzstd-compression-level" }
    ];

    [Test]
    [TestCaseSource(nameof(Modules))]
    public void TheHelpOfACompressionLevelNamesLevelsTheOptionTakes(ICompression module, string option)
    {
        var argument = module.SupportedCommands.Single(x => x.Name == option);
        Assert.That(argument.ValidValues, Is.Not.Null.And.Not.Empty);

        var named = Regex.Matches(argument.LongDescription, @"\d+").Select(x => x.Value).ToList();
        Assert.That(named, Is.Not.Empty, argument.LongDescription);
        Assert.That(named, Is.SubsetOf(argument.ValidValues), argument.LongDescription);
        Assert.That(named, Does.Contain(argument.ValidValues?.Last()), "The highest level is named");
    }
}
