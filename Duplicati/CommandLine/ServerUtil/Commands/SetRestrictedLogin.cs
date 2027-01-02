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

using System.CommandLine;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;

namespace Duplicati.CommandLine.ServerUtil.Commands;

public static class SetRestrictedLogin
{
    public static Command Create()
    {
        var passwordArgument = new Argument<string?>("restricted-password")
        {
            Description = "The password of the restricted login. If it is left out, it is asked for",
            Arity = ArgumentArity.ZeroOrOne
        };
        var levelOption = new Option<RestrictedLoginLevel>("--level")
        {
            Description = "What the login allows: Read (list and browse), Backup (also run backups) or Restore (also restore files)",
            Required = true
        };
        var restoreRootsOption = new Option<string[]>("--restore-root")
        {
            Description = "A folder the login can restore into, besides the original location of the files. Repeat for more folders",
            AllowMultipleArgumentsPerToken = true
        };
        var keepPasswordOption = new Option<bool>("--keep-password")
        {
            Description = "Changes the level and the folders of the current restricted login, and keeps its password"
        };

        var cmd = new Command("set-restricted-login", "Creates or changes a second password for the server, which can not see or change the setup of the backups")
        {
            passwordArgument,
            levelOption,
            restoreRootsOption,
            keepPasswordOption
        };
        cmd.SetAction(async (parseResult, cancellationToken) =>
        {
            var settings = SettingsBinder.GetSettings(parseResult);
            var output = OutputInterceptorBinder.GetConsoleInterceptor(parseResult);
            var password = parseResult.GetValue(passwordArgument);
            var keepPassword = parseResult.GetValue(keepPasswordOption);
            if (keepPassword && !string.IsNullOrWhiteSpace(password))
                throw new UserReportedException("Give either a password or --keep-password, not both");

            var connection = await settings.GetConnectionAsync(output);

            if (!keepPassword)
            {
                if (string.IsNullOrWhiteSpace(password))
                {
                    if (output.JsonOutputMode)
                        throw new UserReportedException("No password provided with json mode.");

                    password = Library.Utility.Utility.ReadSecretFromConsole("Please provide the password of the restricted login: ");
                }

                if (string.IsNullOrWhiteSpace(password))
                    throw new UserReportedException("No password provided");

                if (settings.SecretProvider != null)
                {
                    var opts = new Dictionary<string, string?> { { "password", password } };
                    await settings.ReplaceSecretsAsync(opts).ConfigureAwait(false);
                    password = opts["password"]!;
                }
            }

            var result = await connection.SetRestrictedLoginAsync(new SetRestrictedLoginInputDto(
                keepPassword ? null : password,
                parseResult.GetValue(levelOption),
                parseResult.GetValue(restoreRootsOption) ?? []));

            output.AppendConsoleMessage($"The restricted login is set, with level {result.Level}. Sessions that used it have to log in again.");
            output.SetResult(true);
        });
        return cmd;
    }
}
