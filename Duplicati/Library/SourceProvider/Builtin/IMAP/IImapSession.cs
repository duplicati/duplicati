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

using Duplicati.Library.Interface;

namespace Duplicati.Library.SourceProvider.Builtin.IMAP;

/// <summary>
/// A folder on the IMAP server
/// </summary>
/// <param name="FullName">The full name of the folder, as the server gives it</param>
/// <param name="Separator">The character that separates the levels of the name, or <c>'\0'</c> when the server has no hierarchy</param>
/// <param name="CanSelect">False for a folder that only holds other folders and cannot hold messages</param>
public sealed record ImapFolderInfo(string FullName, char Separator, bool CanSelect);

/// <summary>
/// A message in a folder
/// </summary>
/// <param name="Uid">The unique id of the message in the folder</param>
/// <param name="Size">The size of the message in bytes, as the server reports it</param>
/// <param name="InternalDate">The time the server received the message, if known</param>
public sealed record ImapMessageInfo(uint Uid, long Size, DateTimeOffset? InternalDate);

/// <summary>
/// The messages in a folder
/// </summary>
/// <param name="UidValidity">The UIDVALIDITY of the folder; the unique ids only name the same messages while it stays the same</param>
/// <param name="Messages">The messages</param>
public sealed record ImapFolderContents(uint UidValidity, IReadOnlyList<ImapMessageInfo> Messages);

/// <summary>
/// The operations the IMAP source needs from the server. A session is used by one source at a
/// time, but the backup may read several messages at once, so an implementation must allow calls
/// from several threads.
/// </summary>
public interface IImapSession : IDisposable
{
    /// <summary>
    /// Lists all folders on the server
    /// </summary>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The folders</returns>
    Task<IReadOnlyList<ImapFolderInfo>> ListFoldersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Lists the messages in a folder, without changing their flags
    /// </summary>
    /// <param name="folder">The full name of the folder</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>The messages</returns>
    Task<ImapFolderContents> ListMessagesAsync(string folder, CancellationToken cancellationToken);

    /// <summary>
    /// Reads a whole message as the server stores it, without marking it as read
    /// </summary>
    /// <param name="folder">The full name of the folder</param>
    /// <param name="uidValidity">The UIDVALIDITY the unique id was listed with</param>
    /// <param name="uid">The unique id of the message</param>
    /// <param name="cancellationToken">The cancellation token</param>
    /// <returns>A stream with the message, which the caller disposes</returns>
    /// <exception cref="ImapUidValidityChangedException">The folder was recreated or renumbered after it was listed</exception>
    Task<Stream> OpenMessageAsync(string folder, uint uidValidity, uint uid, CancellationToken cancellationToken);
}

/// <summary>
/// Thrown when the UIDVALIDITY of a folder changed after it was listed, so a unique id may name another message
/// </summary>
/// <param name="folder">The full name of the folder</param>
public sealed class ImapUidValidityChangedException(string folder)
    : UserInformationException(Strings.ImapSourceProvider.UidValidityChanged(folder), "ImapUidValidityChanged")
{
}
