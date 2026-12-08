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
using Duplicati.WebserverCore.Middlewares;
using Duplicati.WebserverCore.Services;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A signin token is handed to a browser, and could be read on the way there,
/// so it must only work once and for a short time.
/// </summary>
public class SigninTokenTests
{
    [Test]
    [Category("Authentication")]
    public void TokensIssuedTogetherAreDifferent()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);

        var first = provider.ReadSigninToken(provider.CreateSigninToken("test", true));
        var second = provider.ReadSigninToken(provider.CreateSigninToken("test", true));

        Assert.That(first.TokenId, Is.Not.Empty);
        Assert.That(second.TokenId, Is.Not.EqualTo(first.TokenId));
    }

    [Test]
    [Category("Authentication")]
    public void ShortLivedTokenExpiresSooner()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);

        var shortLived = provider.ReadSigninToken(provider.CreateSigninToken("test", true));
        var longLived = provider.ReadSigninToken(provider.CreateSigninToken("test", false));

        Assert.That((shortLived.Expiration - shortLived.ValidFrom).TotalSeconds, Is.EqualTo(config.SigninTokenShortLivedDurationInSeconds).Within(2));
        Assert.That((longLived.Expiration - longLived.ValidFrom).TotalSeconds, Is.EqualTo(config.SigninTokenDurationInMinutes * 60).Within(2));
    }

    [Test]
    [Category("Authentication")]
    public void TokenIsOnlyAcceptedOnce()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);
        var tracker = new SigninTokenUseTracker(JWTTokenProvider.TokenClockSkew);

        var token = provider.ReadSigninToken(provider.CreateSigninToken("test", true));
        var other = provider.ReadSigninToken(provider.CreateSigninToken("test", true));

        Assert.That(tracker.TryMarkUsed(token.TokenId, token.Expiration), Is.True);
        Assert.That(tracker.TryMarkUsed(token.TokenId, token.Expiration), Is.False);
        Assert.That(tracker.TryMarkUsed(other.TokenId, other.Expiration), Is.True);
    }

    [Test]
    [Category("Authentication")]
    public void UsedTokenIsRememberedUntilItCanNoLongerBeUsed()
    {
        var skew = TimeSpan.FromSeconds(5);
        var tracker = new SigninTokenUseTracker(skew);

        // Expired, but still accepted by the validation
        var expiration = DateTimeOffset.UtcNow.AddSeconds(-2);
        Assert.That(tracker.TryMarkUsed("a", expiration), Is.True);
        Assert.That(tracker.TryMarkUsed("b", DateTimeOffset.UtcNow.AddMinutes(1)), Is.True);
        Assert.That(tracker.TryMarkUsed("a", expiration), Is.False);

        // Past the point where the validation refuses it, so it is forgotten
        var forgotten = DateTimeOffset.UtcNow.AddSeconds(-10);
        Assert.That(tracker.TryMarkUsed("c", forgotten), Is.True);
        Assert.That(tracker.TryMarkUsed("d", DateTimeOffset.UtcNow.AddMinutes(1)), Is.True);
        Assert.That(tracker.TryMarkUsed("c", forgotten), Is.True);
    }
}
