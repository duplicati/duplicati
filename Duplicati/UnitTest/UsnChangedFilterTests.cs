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
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Threading.Tasks;
using Duplicati.Library.Main;
using Duplicati.Library.Utility;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The journal lists the files that were changed, so when a filter is changed from an exclude to an
/// include, or back, the files must be scanned again. Reading the journal needs an elevated process.
/// </summary>
public class UsnChangedFilterTests : BasicSetupHelper
{
    [SupportedOSPlatform("windows")]
    private static bool IsElevated()
        => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    [Test]
    [Category("USN")]
    [SupportedOSPlatform("windows")]
    public async Task FilesAreScannedAgainWhenAnExcludeBecomesAnInclude([Values] bool startWithInclude)
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("The USN journal is Windows only");
        if (!IsElevated())
            Assert.Ignore("Reading the USN journal needs an elevated process");

        var document = Path.Combine(DATAFOLDER, "document.docx");
        File.WriteAllText(document, "document");

        var options = new Dictionary<string, string>(TestOptions)
        {
            ["usn-policy"] = "required",
            ["snapshot-policy"] = "off"
        };

        foreach (var include in new[] { startWithInclude, !startWithInclude })
        {
            // The document is not changed between the backups, so the journal does not list it
            File.WriteAllText(Path.Combine(DATAFOLDER, "changed.txt"), include.ToString());

            using var c = new Controller("file://" + TARGETFOLDER, options, null);
            TestUtils.AssertResults(await c.BackupAsync([DATAFOLDER], new FilterExpression("*.docx", include)));

            var paths = (await c.ListAsync("*")).Files.Select(x => x.Path).ToList();
            Assert.That(paths.Contains(document), Is.EqualTo(include), include ? "The document is included" : "The document is excluded");
        }
    }
}
