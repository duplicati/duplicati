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

using Duplicati.Server.Database;
using Duplicati.WebserverCore.Abstractions;
using Duplicati.WebserverCore.Dto.V2;
using Microsoft.AspNetCore.Mvc;

namespace Duplicati.WebserverCore.Endpoints.V2;

/// <summary>
/// Endpoint for sending a test email with the email report settings
/// </summary>
public class TestEmail : IEndpointV2
{
    /// <summary>
    /// The API extension that signals the endpoint is available
    /// </summary>
    public const string ApiExtension = "v2:report:test-email";

    /// <summary>
    /// The key of the module that sends emails
    /// </summary>
    private const string SendMailModuleKey = "sendmail";

    /// <summary>
    /// The prefix of the options used by the send mail module
    /// </summary>
    private const string SendMailOptionPrefix = "send-mail-";

    /// <summary>
    /// Maps the endpoint routes
    /// </summary>
    /// <param name="group">The route group builder</param>
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/report/test-email", ([FromServices] Connection connection, [FromServices] IApplicationSettings applicationSettings, [FromBody] TestEmailRequestDto input, CancellationToken cancelToken)
            => ExecuteAsync(connection, applicationSettings, input, cancelToken))
            .RequireAuthorization();
    }

    /// <summary>
    /// Sends a test email
    /// </summary>
    /// <param name="connection">The database connection</param>
    /// <param name="applicationSettings">The application settings</param>
    /// <param name="input">The request</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The response DTO</returns>
    private static async Task<TestEmailResponseDto> ExecuteAsync(Connection connection, IApplicationSettings applicationSettings, TestEmailRequestDto input, CancellationToken cancelToken)
    {
        var outcome = await ReportTestMessage.SendAsync(connection, applicationSettings, SendMailModuleKey, SendMailOptionPrefix,
            input.Options, input.BackupId, input.IncludeGlobalOptions,
            options => string.IsNullOrWhiteSpace(options.GetValueOrDefault("send-mail-to"))
                ? ("No recipient is set", "missing-recipient")
                : null,
            cancelToken).ConfigureAwait(false);

        return outcome.Success
            ? TestEmailResponseDto.Create(outcome.Log)
            : TestEmailResponseDto.CreateFailure(outcome.Error!, outcome.StatusCode, outcome.Log);
    }
}
