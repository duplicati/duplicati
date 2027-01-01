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


using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;

namespace Duplicati.Library.SecretProvider;

/// <summary>
/// Reads and writes the generic credentials of the Windows Credential Manager
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowsCredentialStore
{
    /// <summary>
    /// The type of a credential that a program defines for itself
    /// </summary>
    private const uint CRED_TYPE_GENERIC = 1;
    /// <summary>
    /// Keeps the credential for the user on this computer
    /// </summary>
    private const uint CRED_PERSIST_LOCAL_MACHINE = 2;
    /// <summary>
    /// The largest secret that Windows stores, in bytes
    /// </summary>
    private const int CRED_MAX_CREDENTIAL_BLOB_SIZE = 5 * 512;
    /// <summary>
    /// The error from Windows when there is no credential with the name
    /// </summary>
    private const int ERROR_NOT_FOUND = 1168;

    /// <summary>
    /// A credential
    /// </summary>
    /// <param name="Secret">The secret</param>
    /// <param name="UserName">The user name, or null if there is none</param>
    /// <param name="Comment">The comment, or null if there is none</param>
    public sealed record StoredCredential(string Secret, string? UserName, string? Comment);

    /// <summary>
    /// Reads a credential
    /// </summary>
    /// <param name="name">The name of the credential</param>
    /// <returns>The credential, or null if there is none with the name</returns>
    /// <exception cref="Win32Exception">Windows could not read the credential</exception>
    public static StoredCredential? Read(string name)
    {
        if (!CredReadW(name, CRED_TYPE_GENERIC, 0, out var pointer))
        {
            // Only a missing credential is reported as null. Any other error, such as a logon session
            // without a credential store, would otherwise look like a missing key and let a write replace it.
            var error = Marshal.GetLastWin32Error();
            if (error == ERROR_NOT_FOUND)
                return null;

            throw new Win32Exception(error);
        }

        try
        {
            var data = Marshal.PtrToStructure<CREDENTIALW>(pointer);
            var secret = data.CredentialBlob == IntPtr.Zero
                ? ""
                : Marshal.PtrToStringUni(data.CredentialBlob, (int)data.CredentialBlobSize / sizeof(char));
            return new StoredCredential(secret, data.UserName, data.Comment);
        }
        finally
        {
            CredFree(pointer);
        }
    }

    /// <summary>
    /// Writes a credential, and replaces the one with the same name
    /// </summary>
    /// <param name="name">The name of the credential</param>
    /// <param name="credential">The credential</param>
    public static void Write(string name, StoredCredential credential)
    {
        var secret = Encoding.Unicode.GetBytes(credential.Secret);
        if (secret.Length > CRED_MAX_CREDENTIAL_BLOB_SIZE)
            throw new ArgumentOutOfRangeException(null, $"The secret is longer than the {CRED_MAX_CREDENTIAL_BLOB_SIZE / sizeof(char)} characters that Windows can store");

        var pin = GCHandle.Alloc(secret, GCHandleType.Pinned);
        try
        {
            var data = new CREDENTIALW
            {
                Type = CRED_TYPE_GENERIC,
                TargetName = name,
                Comment = credential.Comment,
                CredentialBlobSize = (uint)secret.Length,
                CredentialBlob = pin.AddrOfPinnedObject(),
                Persist = CRED_PERSIST_LOCAL_MACHINE,
                UserName = credential.UserName
            };

            if (!CredWriteW(in data, 0))
                throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally
        {
            Array.Clear(secret);
            pin.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDENTIALW
    {
        public uint Flags;
        public uint Type;
        public string TargetName;
        public string? Comment;
        public FILETIME LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public uint Persist;
        public uint AttributeCount;
        public IntPtr Attributes;
        public string? TargetAlias;
        public string? UserName;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredReadW(string targetName, uint type, uint flags, out IntPtr credential);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CredWriteW(in CREDENTIALW credential, uint flags);

    [DllImport("advapi32.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern void CredFree(IntPtr buffer);
}
