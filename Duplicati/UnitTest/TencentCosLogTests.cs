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
using System.Collections.Generic;
using System.Threading;
using Duplicati.Library.Backend.TencentCOS;
using Duplicati.Library.Logging;
using NUnit.Framework;

namespace Duplicati.UnitTest;

[TestFixture]
[Category("Backend")]
public class TencentCosLogTests
{
    /// <summary>
    /// The connection test logs what it connects to, but not the credentials
    /// </summary>
    [Test]
    public void AFailedConnectionTestDoesNotLogTheCredentials()
    {
        var messages = new List<string>();
        using var backend = new COS("cos://folder", new Dictionary<string, string?>
        {
            ["cos-app-id"] = "1",
            ["cos-bucket"] = "mybucket-1",
            // Not valid in a host name, so the request fails before it uses the network
            ["cos-region"] = "in valid",
            ["cos-secret-id"] = "mysecretid",
            ["cos-secret-key"] = "mysecretkey"
        });

        using (Log.StartScope(entry => { lock (messages) messages.Add(entry.ToString()); }, _ => true))
            Assert.That(async () => await backend.TestAsync(false, CancellationToken.None), Throws.Exception);

        Assert.That(messages, Has.Some.Contains("mybucket-1").And.Some.Contains("in valid"));
        Assert.That(messages, Has.None.Contains("mysecretid").And.None.Contains("mysecretkey"));
    }
}
