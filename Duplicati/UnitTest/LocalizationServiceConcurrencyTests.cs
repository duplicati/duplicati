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

using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Localization;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The server translates for several requests at the same time
/// </summary>
[TestFixture]
[Category("Localization")]
public class LocalizationServiceConcurrencyTests
{
    [Test]
    public void TheServiceOfACultureCanBeLoadedByManyThreads()
    {
        const int threads = 16;
        var cultures = LocalizationService.AllLocales.Take(100).Select(x => new CultureInfo(x)).ToArray();
        var services = new ILocalizationService[threads][];
        using var barrier = new Barrier(threads);

        Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, t =>
        {
            services[t] = new ILocalizationService[cultures.Length];
            barrier.SignalAndWait();
            for (var i = 0; i < cultures.Length; i++)
                services[t][i] = LocalizationService.Get(cultures[i]);
        });

        for (var i = 0; i < cultures.Length; i++)
            Assert.That(services.Select(x => x[i]).Distinct().Count(), Is.EqualTo(1), $"The culture {cultures[i].Name} was loaded more than once");
    }
}
