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

using Duplicati.WebserverCore.Middlewares;
using Microsoft.IdentityModel.Tokens;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// A refresh token also accepts the nonce the client had before it, for a short while, because
/// a browser can store the new token without the page getting the new nonce
/// </summary>
[TestFixture]
[Category("Server")]
public class RefreshTokenPreviousNonceTests
{
    [Test]
    public void TheNonceFromBeforeIsAcceptedWithTheNextToken()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);
        var (first, firstNonce) = provider.CreateRefreshToken("user", "family", 0, false);
        var (second, secondNonce) = provider.CreateNextRefreshToken(provider.ReadRefreshToken(first, firstNonce), 1, false);

        Assert.That(provider.ReadRefreshToken(second, secondNonce).Counter, Is.EqualTo(1));
        Assert.That(provider.ReadRefreshToken(second, firstNonce).Counter, Is.EqualTo(1));
        Assert.Throws<SecurityTokenValidationException>(() => provider.ReadRefreshToken(second, "not-the-nonce"));
        Assert.Throws<SecurityTokenValidationException>(() => provider.ReadRefreshToken(second, null));
    }

    [Test]
    public void ANonceTwoStepsBackIsRefused()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);
        var (first, firstNonce) = provider.CreateRefreshToken("user", "family", 0, false);
        var (second, secondNonce) = provider.CreateNextRefreshToken(provider.ReadRefreshToken(first, firstNonce), 1, false);

        // The client got the second nonce, so the third token is made for that one
        var (third, _) = provider.CreateNextRefreshToken(provider.ReadRefreshToken(second, secondNonce), 2, false);

        Assert.That(provider.ReadRefreshToken(third, secondNonce).Counter, Is.EqualTo(2));
        Assert.Throws<SecurityTokenValidationException>(() => provider.ReadRefreshToken(third, firstNonce));
    }

    [Test]
    public void TheNonceFromBeforeIsRefusedAfterTheTimeForALostAnswer()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);
        var (first, firstNonce) = provider.CreateRefreshToken("user", "family", 0, false);
        var (second, secondNonce) = provider.CreateNextRefreshToken(provider.ReadRefreshToken(first, firstNonce), 1, false);

        // The token was made just now, so any time that has passed is past this limit
        config = config with { MaxRefreshTokenDriftSeconds = -1 };

        Assert.Throws<SecurityTokenValidationException>(() => provider.ReadRefreshToken(second, firstNonce));
        Assert.That(provider.ReadRefreshToken(second, secondNonce).Counter, Is.EqualTo(1));
    }

    [Test]
    public void TheNonceFromBeforeIsRefusedWhenNoStepBehindIsAllowed()
    {
        var config = JWTConfig.Create();
        var provider = new JWTTokenProvider(() => config);
        var (first, firstNonce) = provider.CreateRefreshToken("user", "family", 0, false);
        var (second, _) = provider.CreateNextRefreshToken(provider.ReadRefreshToken(first, firstNonce), 1, false);

        config = config with { MaxRefreshTokenDrift = 0 };

        Assert.Throws<SecurityTokenValidationException>(() => provider.ReadRefreshToken(second, firstNonce));
    }
}
