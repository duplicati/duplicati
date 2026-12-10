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
using System.Threading.Tasks;
using Duplicati.Library.Localization;
using Duplicati.WebserverCore.Middlewares;
using Microsoft.AspNetCore.Http;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the language filter runs the request in the language of the X-UI-Language header
/// </summary>
[TestFixture]
public class LanguageFilterTests
{
    private static async Task<string> CultureSeenByRequestAsync(string? header)
    {
        var httpContext = new DefaultHttpContext();
        if (header != null)
            httpContext.Request.Headers["X-UI-Language"] = header;

        string? seen = null;
        await new LanguageFilter().InvokeAsync(
            new DefaultEndpointFilterInvocationContext(httpContext),
            _ =>
            {
                seen = LocalizationService.CurrentUI.Culture.Name;
                return ValueTask.FromResult<object?>(null);
            });

        return seen!;
    }

    [Test]
    public async Task TheHeaderSetsTheLanguageOfTheRequest()
    {
        Assert.That(await CultureSeenByRequestAsync("de_DE"), Is.EqualTo("de-DE"));
        Assert.That(await CultureSeenByRequestAsync("fr"), Is.EqualTo("fr"));
    }

    [Test]
    public async Task WithoutAValidHeaderTheCurrentUILanguageIsUsed()
    {
        var expected = LocalizationService.CurrentUI.Culture.Name;
        Assert.That(await CultureSeenByRequestAsync(null), Is.EqualTo(expected));
        Assert.That(await CultureSeenByRequestAsync(" "), Is.EqualTo(expected));
        Assert.That(await CultureSeenByRequestAsync("not a culture!"), Is.EqualTo(expected));
    }
}
