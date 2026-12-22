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
/// Endpoint for sending a test message with the Telegram report settings
/// </summary>
public class TestTelegram : IEndpointV2
{
    /// <summary>
    /// The API extension that signals the endpoint is available
    /// </summary>
    public const string ApiExtension = "v2:report:test-telegram";

    /// <summary>
    /// The key of the module that sends Telegram messages
    /// </summary>
    private const string TelegramModuleKey = "sendtelegram";

    /// <summary>
    /// The prefix of the options used by the Telegram module
    /// </summary>
    private const string TelegramOptionPrefix = "send-telegram-";

    /// <summary>
    /// The options that must be set, with the status code returned when one is missing
    /// </summary>
    private static readonly (string Option, string StatusCode)[] RequiredOptions =
    [
        ("send-telegram-bot-id", "missing-bot-id"),
        ("send-telegram-api-key", "missing-api-key"),
        ("send-telegram-channel-id", "missing-channel-id"),
    ];

    /// <summary>
    /// Maps the endpoint routes
    /// </summary>
    /// <param name="group">The route group builder</param>
    public static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/report/test-telegram", ([FromServices] Connection connection, [FromServices] IApplicationSettings applicationSettings, [FromBody] TestTelegramRequestDto input, CancellationToken cancelToken)
            => ExecuteAsync(connection, applicationSettings, input, cancelToken))
            .RequireAuthorization();
    }

    /// <summary>
    /// Sends a test message
    /// </summary>
    /// <param name="connection">The database connection</param>
    /// <param name="applicationSettings">The application settings</param>
    /// <param name="input">The request</param>
    /// <param name="cancelToken">The cancellation token</param>
    /// <returns>The response DTO</returns>
    private static async Task<TestTelegramResponseDto> ExecuteAsync(Connection connection, IApplicationSettings applicationSettings, TestTelegramRequestDto input, CancellationToken cancelToken)
    {
        var outcome = await ReportTestMessage.SendAsync(connection, applicationSettings, TelegramModuleKey, TelegramOptionPrefix,
            input.Options, input.BackupId, input.IncludeGlobalOptions,
            options =>
            {
                foreach (var (option, statusCode) in RequiredOptions)
                    if (string.IsNullOrWhiteSpace(options.GetValueOrDefault(option)))
                        return ($"The option --{option} is not set", statusCode);
                return null;
            },
            cancelToken).ConfigureAwait(false);

        return outcome.Success
            ? TestTelegramResponseDto.Create(outcome.Log)
            : TestTelegramResponseDto.CreateFailure(outcome.Error!, outcome.StatusCode, outcome.Log);
    }
}
