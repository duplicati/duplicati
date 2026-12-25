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

namespace Duplicati.WebserverCore.Abstractions;

/// <summary>
/// What the restricted login allows; each level includes the ones before it
/// </summary>
public enum RestrictedLoginLevel
{
    /// <summary>
    /// See the backups, the tasks and the notifications, and browse backup contents
    /// </summary>
    Read,
    /// <summary>
    /// Also run backups, stop tasks, and pause and resume the server
    /// </summary>
    Backup,
    /// <summary>
    /// Also restore files
    /// </summary>
    Restore
}

/// <summary>
/// The rules of the restricted login. The password is not a part of it.
/// </summary>
/// <param name="Level">What the login allows</param>
/// <param name="RestoreRoots">The folders the login can restore into, besides the original location of the files</param>
public sealed record RestrictedLoginEntry(RestrictedLoginLevel Level, string[] RestoreRoots);

/// <summary>
/// Keeps the restricted login: a second password for the server, which gives access to a part of the API
/// </summary>
public interface IRestrictedLoginStore
{
    /// <summary>
    /// The user ID in the tokens of a session that was started with the restricted login
    /// </summary>
    public const string UserId = "restricted-login";

    /// <summary>
    /// Gets the rules of the restricted login
    /// </summary>
    /// <returns>The rules, or <c>null</c> if there is no restricted login</returns>
    RestrictedLoginEntry? Get();

    /// <summary>
    /// Checks a password against the one of the restricted login
    /// </summary>
    /// <param name="password">The password to check</param>
    /// <returns><c>true</c> if there is a restricted login, and it has this password</returns>
    bool VerifyPassword(string password);

    /// <summary>
    /// Creates or replaces the restricted login
    /// </summary>
    /// <param name="password">The password, or <c>null</c> to keep the current one</param>
    /// <param name="entry">The rules of the login</param>
    /// <returns><c>false</c> if no password was given, and there is none to keep</returns>
    bool Set(string? password, RestrictedLoginEntry entry);

    /// <summary>
    /// Removes the restricted login
    /// </summary>
    /// <returns><c>false</c> if there was none</returns>
    bool Remove();
}
