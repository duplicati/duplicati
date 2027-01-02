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
/// <summary>
/// A restore destination that keeps what is written to a file on this machine until the file is
/// complete, such as one that uploads it. A restore commits each file once its content is checked
/// and its metadata is written, and discards it otherwise.
/// </summary>

using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using Amazon.Runtime;
using Duplicati.Library.Interface;
using Duplicati.Library.Utility;
using Renci.SshNet.Common;

namespace Duplicati.Library.Backends;

/// <summary>
/// Tells the errors of the backends apart
/// </summary>
public static class BackendErrors
{
    /// <summary>
    /// The help ids of the errors for a login that is refused
    /// </summary>
    private static readonly string[] LOGIN_HELP_IDS = ["OAuthLoginError", "MissingAuthID", Backend.SMB.SMBShareConnection.LOGIN_FAILED_HELP_ID];

    /// <summary>
    /// The error codes of S3 for a login that is refused
    /// </summary>
    private static readonly string[] LOGIN_S3_CODES = ["InvalidAccessKeyId", "SignatureDoesNotMatch"];

    /// <summary>
    /// Checks if a server cannot be connected to with the settings that are used, as it refuses the
    /// login or the folder, or is not the trusted one, so trying again gives the same error
    /// </summary>
    /// <param name="exception">The error of the backend</param>
    /// <returns><c>true</c> if the settings must be changed</returns>
    public static bool IsConnectionRefusal(Exception exception)
    {
        for (var ex = exception; ex != null; ex = ex.InnerException)
            if (ex is SshAuthenticationException or HostKeyException or SslCertificateValidator.InvalidCertificateException or FolderAccessDeniedException
                || ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized }
                || (ex is AmazonServiceException s3Ex && LOGIN_S3_CODES.Contains(s3Ex.ErrorCode))
                || (ex is UserInformationException userEx && LOGIN_HELP_IDS.Contains(userEx.HelpID)))
                return true;

        return false;
    }
}
