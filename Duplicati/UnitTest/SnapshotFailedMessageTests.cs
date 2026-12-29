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
using System.IO;
using System.Reflection;
using Duplicati.Library.Snapshots.Windows;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// The message for a snapshot that cannot be created tells what the user needs to know to solve it (#8542)
/// </summary>
public class SnapshotFailedMessageTests
{
    [Test]
    [Category("Targeted")]
    public void WithoutPermissionsTheProgramAndTheUserAreNamed()
    {
        var program = Path.GetFileNameWithoutExtension(Environment.ProcessPath);
        Assert.Multiple(() =>
        {
            Assert.That(Library.Main.Strings.Common.SnapshotFailedError("the reason", false, false), Does.Contain(program).And.Contain(Environment.UserName).And.EndWith("the reason"));
            Assert.That(Library.Main.Strings.Common.SnapshotFailedError("the reason", true, false), Does.Not.Contain(program).And.EndWith("the reason"));
        });
    }

    [Test]
    [Category("Targeted")]
    [Platform("Win")]
    public void AnErrorFromAWindowsComponentIsInTheMessage()
    {
        // The stream opens the file in its constructor, as the snapshot provider asks for access in its own
        var ex = Assert.Throws<NotImplementedException>(() => WindowsShimLoader.NewBackupDataStream(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))))!;
        Assert.That(ex.InnerException, Is.InstanceOf<TargetInvocationException>());
        Assert.That(ex.Message, Does.Contain(ex.InnerException!.InnerException!.Message).And.Not.Contain(ex.InnerException.Message));
    }
}
