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
namespace Duplicati.WebserverCore.Dto;

/// <summary>
/// The import backup input DTO
/// </summary>
/// <param name="config">The base64 encoded backup configuration</param>
/// <param name="cmdline">Whether the backup should be imported from a command line</param>
/// <param name="import_metadata">Whether the metadata should be imported</param>
/// <param name="direct">Whether the backup should be imported and created directly</param>
/// <param name="passphrase">The passphrase to use for the backup configuration</param>
/// <param name="temporary">Whether the backup should be created as temporary</param>
/// <param name="replace_settings">Settings to replace in the imported backup configuration</param>
/// <param name="expand_env_vars">Whether %VAR% environment variables in the configuration are expanded with the values of the server</param>
/// <param name="global_options">What to do with the global advanced options in the configuration: "ignore" (the default), "merge" into the backup, or "apply" as global options of this server (only with direct)</param>
/// <param name="keep_database_path">Whether the backup keeps using the local database named in the configuration, instead of getting a new one. The import fails if the database does not exist or another backup uses it.</param>
public sealed record ImportBackupInputDto
(
    string config,
    bool? cmdline,
    bool? import_metadata,
    bool? direct,
    string? passphrase,
    bool? temporary,
    Dictionary<string, string>? replace_settings,
    bool? expand_env_vars = null,
    string? global_options = null,
    bool? keep_database_path = null
);