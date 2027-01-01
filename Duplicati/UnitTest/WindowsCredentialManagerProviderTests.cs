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
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.SecretProvider;
using NUnit.Framework;

namespace Duplicati.UnitTest;

/// <summary>
/// Tests the secrets in the Windows Credential Manager. Each test uses a name of its own, and removes it.
/// </summary>
[TestFixture]
[Category("SecretProviders")]
[SupportedOSPlatform("windows")]
public class WindowsCredentialManagerProviderTests
{
    private const int GenericCredential = 1;

    private string _key = "";
    private WindowsCredentialManagerProvider _provider = null!;

    [SetUp]
    public async Task SetUpAsync()
    {
        if (!OperatingSystem.IsWindows())
            Assert.Ignore("The Credential Manager is Windows-only.");

        _key = $"duplicati-test-{Guid.NewGuid():N}";
        _provider = new WindowsCredentialManagerProvider();
        await _provider.InitializeAsync(new Uri("wincred://"), CancellationToken.None);
    }

    [TearDown]
    public void TearDown()
    {
        if (OperatingSystem.IsWindows())
            CredDeleteW(_key, GenericCredential, 0);
    }

    [TestCase("value")]
    [TestCase("pässwörd 日本語 \"quoted\"")]
    public async Task ReadsWhatWasWritten_Async(string value)
    {
        await _provider.SetSecretAsync(_key, value, overwrite: false, CancellationToken.None);

        var result = await _provider.ResolveSecretsAsync([_key], CancellationToken.None);
        Assert.That(result[_key], Is.EqualTo(value));
    }

    [Test]
    public void AMissingKeyIsReported()
        => Assert.That(async () => await _provider.ResolveSecretsAsync([_key], CancellationToken.None),
            Throws.InstanceOf<UserInformationException>().With.Message.Contains(_key));

    [Test]
    public void AnErrorFromWindowsIsNotReportedAsAMissingKey()
        // Windows refuses an empty name, which is not the same as not finding it
        => Assert.That(async () => await _provider.ResolveSecretsAsync([""], CancellationToken.None),
            Throws.InstanceOf<System.ComponentModel.Win32Exception>());

    [Test]
    public async Task AnExistingKeyIsOnlyOverwrittenWhenAsked_Async()
    {
        await _provider.SetSecretAsync(_key, "first", overwrite: false, CancellationToken.None);
        Assert.That(async () => await _provider.SetSecretAsync(_key, "second", overwrite: false, CancellationToken.None),
            Throws.InstanceOf<UserInformationException>());
        Assert.That((await _provider.ResolveSecretsAsync([_key], CancellationToken.None))[_key], Is.EqualTo("first"));

        await _provider.SetSecretAsync(_key, "second", overwrite: true, CancellationToken.None);
        Assert.That((await _provider.ResolveSecretsAsync([_key], CancellationToken.None))[_key], Is.EqualTo("second"));
    }

    [Test]
    public async Task OverwritingKeepsTheUserNameAndTheComment_Async()
    {
        Write(_key, "first", "some user", "some comment");

        await _provider.SetSecretAsync(_key, "second", overwrite: true, CancellationToken.None);

        // Stored for this computer (2), so it is not lost when the user logs out
        Assert.That(Read(_key), Is.EqualTo(("second", "some user", "some comment", 2)));
    }

    [Test]
    public void AValueThatIsTooLongIsRejected()
        // Windows stores up to 2560 bytes, and a character is two bytes
        => Assert.That(async () => await _provider.SetSecretAsync(_key, new string('a', 1281), overwrite: false, CancellationToken.None),
            Throws.InstanceOf<ArgumentOutOfRangeException>());

    [Test]
    public async Task TheLongestValueIsStored_Async()
    {
        var value = new string('a', 1280);
        await _provider.SetSecretAsync(_key, value, overwrite: false, CancellationToken.None);
        Assert.That((await _provider.ResolveSecretsAsync([_key], CancellationToken.None))[_key], Is.EqualTo(value));
    }

    private static (string? Value, string? UserName, string? Comment, int Persist) Read(string key)
    {
        Assert.That(CredReadW(key, GenericCredential, 0, out var pointer), Is.True);
        try
        {
            var data = Marshal.PtrToStructure<Credential>(pointer);
            return (Marshal.PtrToStringUni(data.Blob, data.BlobSize / 2), data.UserName, data.Comment, data.Persist);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    private static void Write(string key, string value, string userName, string comment)
    {
        var bytes = Encoding.Unicode.GetBytes(value);
        var blob = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, blob, bytes.Length);
            var data = new Credential { Type = GenericCredential, TargetName = key, Comment = comment, UserName = userName, Blob = blob, BlobSize = bytes.Length, Persist = 1 };
            Assert.That(CredWriteW(ref data, 0), Is.True);
        }
        finally
        {
            Marshal.FreeHGlobal(blob);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags;
        public int Type;
        public string TargetName;
        public string? Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int BlobSize;
        public IntPtr Blob;
        public int Persist;
        public int AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredReadW(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredWriteW(ref Credential credential, int flags);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool CredDeleteW(string target, int type, int flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(IntPtr buffer);
}
