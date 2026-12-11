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

using Duplicati.Library.Utility;
using NUnit.Framework;

/// <summary>
/// Allows the OAuth servers that the tests answer as, for the whole test run.
/// An AuthID is only sent to the built-in OAuth servers unless a server is listed when the
/// program starts. The tests run several programs in this process, and each sets the list when
/// it starts, so the servers of the tests are allowed with any list. The fixture has no
/// namespace, so it covers every test in the assembly.
/// </summary>
[SetUpFixture]
public class OAuthTestServers
{
    /// <summary>
    /// The servers that the tests answer as, none of which can be reached
    /// </summary>
    private const string Servers = "http://oauth.invalid,https://oauth.example.invalid,http://127.0.0.1:1";

    [OneTimeSetUp]
    public void SetUp() => OAuthServerAllowList.AllowForTests(Servers);

    [OneTimeTearDown]
    public void TearDown() => OAuthServerAllowList.AllowForTests(null);
}
