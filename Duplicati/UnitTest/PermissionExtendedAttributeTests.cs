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


using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Versioning;
using Duplicati.Library.Common.IO;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests that the extended attributes that are permissions are only restored with the permissions
/// </summary>
[TestFixture]
[Platform("Linux,MacOsX")]
[SupportedOSPlatform("linux")]
[SupportedOSPlatform("macOS")]
public class PermissionExtendedAttributeTests : BasicSetupHelper
{
    [Test]
    [Category("Restore")]
    [TestCase("security.capability", true)]
    [TestCase("security.selinux", true)]
    [TestCase("system.posix_acl_access", true)]
    [TestCase("system.posix_acl_default", true)]
    [TestCase("trusted.overlay.opaque", true)]
    [TestCase("SECURITY.capability", true)]
    [TestCase("user.comment", false)]
    [TestCase("user.security.capability", false)]
    [TestCase("securityx", false)]
    [TestCase("com.apple.quarantine", false)]
    public void PermissionNamespacesAreRecognized(string name, bool expected)
    {
        Assert.That(SystemIOLinux.IsPermissionExtendedAttribute(name), Is.EqualTo(expected));
    }

    [Test]
    [Category("Restore")]
    [Platform("Linux")]
    public void FileCapabilityIsNotRestoredWithoutPermissions()
    {
        var file = Path.Combine(DATAFOLDER, "capability-target");
        File.WriteAllText(file, "data");

        // cap_setuid+ep as a version 2 capability blob
        var capability = new byte[] { 0x00, 0x00, 0x00, 0x02, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
        var metadata = new Dictionary<string, string>
        {
            ["unix-ext:security.capability"] = Convert.ToBase64String(capability)
        };

        // As root this would set the capability, and as another user it would fail, if the attribute was not skipped
        Assert.DoesNotThrow(() => SystemIO.IO_OS.SetMetadata(new PathString(file), metadata, false));
        Assert.That(SystemIO.IO_OS.GetMetadata(new PathString(file), false, false).ContainsKey("unix-ext:security.capability"), Is.False);
    }
}
