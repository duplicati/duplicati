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
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Common.IO;
using Duplicati.Library.Snapshots.Windows;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests for the parts of the Windows snapshots that are shared by the whole process,
/// which tasks that run at the same time must not take from each other
/// </summary>
[TestFixture]
[Platform("Win")]
[NonParallelizable]
public class SnapshotSharedStateTests
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PRIVILEGE_SET
    {
        public int PrivilegeCount;
        public int Control;
        public LUID Luid;
        public int Attributes;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, int desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValue(string? systemName, string name, out LUID luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool PrivilegeCheck(IntPtr clientToken, ref PRIVILEGE_SET requiredPrivileges, out bool result);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>
    /// Checks if a privilege is enabled on the process token
    /// </summary>
    private static bool IsEnabled(string privilegeName)
    {
        const int TOKEN_QUERY = 0x8;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, out var token))
            throw new System.ComponentModel.Win32Exception();
        try
        {
            if (!LookupPrivilegeValue(null, privilegeName, out var luid))
                throw new System.ComponentModel.Win32Exception();
            var set = new PRIVILEGE_SET { PrivilegeCount = 1, Control = 1, Luid = luid };
            if (!PrivilegeCheck(token, ref set, out var result))
                throw new System.ComponentModel.Win32Exception();
            return result;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    // The shutdown privilege is in the token of a normal user, but not enabled, so it shows the
    // same as the backup privilege of a service without needing one. Enabling it shuts nothing down.
    [Test]
    public void APrivilegeStaysEnabledUntilTheLastScopeEnds()
    {
        const string Name = "SeShutdownPrivilege";
        Assume.That(IsEnabled(Name), Is.False, "The shutdown privilege is already enabled for this process");

        var first = WindowsShimLoader.NewPrivilegeScope("Shutdown");
        var second = WindowsShimLoader.NewPrivilegeScope("Shutdown");
        try
        {
            Assert.That(IsEnabled(Name), Is.True);

            // The task that started first finishes while the other one still runs
            first.Dispose();
            first.Dispose();
            Assert.That(IsEnabled(Name), Is.True, "The privilege was turned off for the task that still runs");
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }

        Assert.That(IsEnabled(Name), Is.False, "The privilege was not put back when the last scope ended");
    }

    // Windows finds a privilege whatever the case of its name, so the scopes must count it as one
    [Test]
    public void APrivilegeNamedInAnotherCaseIsTheSamePrivilege()
    {
        const string Name = "SeShutdownPrivilege";
        Assume.That(IsEnabled(Name), Is.False, "The shutdown privilege is already enabled for this process");

        var first = WindowsShimLoader.NewPrivilegeScope("Shutdown");
        var second = WindowsShimLoader.NewPrivilegeScope("shutdown");
        try
        {
            first.Dispose();
            Assert.That(IsEnabled(Name), Is.True, "The privilege was turned off for the scope that still uses it");
        }
        finally
        {
            first.Dispose();
            second.Dispose();
        }

        Assert.That(IsEnabled(Name), Is.False, "The privilege was not put back when the last scope ended");
    }

    [Test]
    public void SnapshotsMappedAtTheSameTimeGetDifferentDriveLetters()
    {
        const int Mappings = 6;
        var folders = Enumerable.Range(0, Mappings)
            .Select(_ => Directory.CreateTempSubdirectory("duplicati-dosdevice-").FullName)
            .ToList();
        try
        {
            for (var round = 0; round < 10; round++)
            {
                using var start = new Barrier(Mappings);
                var mapped = new DefineDosDevice?[Mappings];
                try
                {
                    var tasks = Enumerable.Range(0, Mappings).Select(i => Task.Run(() =>
                    {
                        start.SignalAndWait();
                        mapped[i] = new DefineDosDevice(folders[i]);
                    })).ToArray();
                    Task.WaitAll(tasks);

                    var drives = mapped.Select(x => x!.Drive).ToList();
                    Assert.That(drives, Is.Unique, $"Round {round}: {string.Join(", ", drives)}");

                    // Each letter leads to the folder it was made for
                    for (var i = 0; i < Mappings; i++)
                    {
                        var marker = Path.Combine(folders[i], "marker.txt");
                        File.WriteAllText(marker, folders[i]);
                        Assert.That(File.ReadAllText(Path.Combine(drives[i] + "\\", "marker.txt")), Is.EqualTo(folders[i]));
                    }
                }
                finally
                {
                    foreach (var m in mapped)
                        m?.Dispose();
                }
            }
        }
        finally
        {
            foreach (var folder in folders)
                Directory.Delete(folder, true);
        }
    }
}
