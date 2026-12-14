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

using Duplicati.Library.Localization.Short;

namespace Duplicati.Library.SourceProvider.Strings;

internal static class ImapSourceProvider
{
    public static string DisplayName => LC.L(@"IMAP mailbox");
    public static string Description => LC.L(@"Backs up the messages of an IMAP mailbox. Each folder becomes a folder, and each message a file named after its unique id, with the message exactly as the server stores it (.eml). The folders are opened read-only, so the messages are not marked as read.");
    public static string MissingHost => LC.L(@"The IMAP source needs a server name, as in imap://mail.example.com/");
    public static string MissingCredentials => LC.L(@"The IMAP source needs a username and a password (--auth-username and --auth-password)");
    public static string RootFolderNotFound(string folder) => LC.L(@"The folder ""{0}"" was not found on the IMAP server", folder);
    public static string UidValidityChanged(string folder) => LC.L(@"The folder ""{0}"" was recreated or renumbered on the server while the backup ran, so its messages are not read. Run the backup again.", folder);
}
