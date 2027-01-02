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

using Duplicati.WebserverCore.Abstractions;

namespace Duplicati.WebserverCore.Dto.V2;

/// <summary>
/// The restricted login of the server
/// </summary>
/// <param name="Enabled">True if there is a restricted login</param>
/// <param name="Level">What the login allows, or <c>null</c> if there is none</param>
/// <param name="RestoreRoots">The folders the login can restore into, besides the original location of the files</param>
public sealed record RestrictedLoginDto(
    bool Enabled,
    RestrictedLoginLevel? Level,
    string[] RestoreRoots);

/// <summary>
/// The request to create or change the restricted login
/// </summary>
/// <param name="Password">The password of the login, or <c>null</c> to keep the current one</param>
/// <param name="Level">What the login allows</param>
/// <param name="RestoreRoots">The folders the login can restore into, besides the original location of the files, or <c>null</c> for none</param>
public sealed record SetRestrictedLoginInputDto(
    string? Password,
    RestrictedLoginLevel Level,
    string[]? RestoreRoots);
