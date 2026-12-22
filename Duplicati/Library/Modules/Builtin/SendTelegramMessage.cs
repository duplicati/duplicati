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

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duplicati.Library.Interface;
using Duplicati.Library.ResultSerialization;
using Duplicati.Library.Utility;

namespace Duplicati.Library.Modules.Builtin;

public class SendTelegramMessage : ReportHelper, ITestMessageModule
{
    /// <summary>
    /// The tag used for log messages
    /// </summary>
    private static readonly string LOGTAG = Logging.Log.LogTagFromType<SendTelegramMessage>();

    /// <summary>
    /// The timeout for the HTTP request
    /// </summary>
    private static readonly TimeSpan REQUEST_TIMEOUT = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The timeout for each request to Telegram; replaced by tests
    /// </summary>
    internal TimeSpan RequestTimeout { get; set; } = REQUEST_TIMEOUT;

    #region Option names
    /// <summary>
    /// Option used to specify Telegram bot ID
    /// </summary>
    private const string OPTION_BOTID = "send-telegram-bot-id";
    /// <summary>
    /// Option used to specify Telegram bot API key
    /// </summary>
    private const string OPTION_APIKEY = "send-telegram-api-key";
    /// <summary>
    /// Option used to specify channel to send to
    /// </summary>
    private const string OPTION_CHANNEL = "send-telegram-channel-id";
    /// <summary>
    /// Option used to specify the topic ID to be used in telegram groups.
    /// </summary>
    private const string OPTION_TOPICID = "send-telegram-topid-id";
    /// <summary>
    /// Option used to specify report body
    /// </summary>
    private const string OPTION_MESSAGE = "send-telegram-message";
    /// <summary>
    /// Option used to specify report level
    /// </summary>
    private const string OPTION_SENDLEVEL = "send-telegram-level";
    /// <summary>
    /// Option used to specify if reports are sent for other operations than backups
    /// </summary>
    private const string OPTION_SENDALL = "send-telegram-any-operation";
    /// <summary>
    /// Option used to specify the list of operations that send reports
    /// </summary>
    private const string OPTION_SEND_OPERATIONS = "send-telegram-operations";
    /// <summary>
    /// Option used to specify what format the result is sent in.
    /// </summary>
    private const string OPTION_RESULT_FORMAT = "send-telegram-result-output-format";
    /// <summary>
    /// Option used to pick the bundled template that renders the result
    /// </summary>
    private const string OPTION_RESULT_TEMPLATE = "send-telegram-result-template";
    /// <summary>
    /// Option used to specify extra parameters
    /// </summary>
    private const string OPTION_EXTRA_PARAMETERS = "send-telegram-extra-parameters";

    /// <summary>
    /// Option used to set the log level
    /// </summary>
    private const string OPTION_LOG_LEVEL = "send-telegram-log-level";
    /// <summary>
    /// Option used to set the log level
    /// </summary>
    private const string OPTION_LOG_FILTER = "send-telegram-log-filter";
    /// <summary>
    /// Option used to set the maximum number of log lines
    /// </summary>
    private const string OPTION_MAX_LOG_LINES = "send-telegram-max-log-lines";

    /// <summary>
    /// Telegram message maximum length.
    /// </summary>
    private const int TELEGRAM_MAX_LENGTH = 4096;

    /// <summary>
    /// Length of a chunk of a split message, leaving room for the "Part n/total:" line.
    /// </summary>
    private const int TELEGRAM_CHUNK_LENGTH = TELEGRAM_MAX_LENGTH - 20;

    #endregion

    #region Option defaults
    /// <summary>
    /// The default message body
    /// </summary>
    protected override string DEFAULT_BODY => string.Format("Duplicati %OPERATIONNAME% report for %backup-name%{0}{0} %RESULT%", Environment.NewLine);
    /// <summary>
    /// Don't use the subject for telegram
    /// </summary>
    protected override string DEFAULT_SUBJECT => string.Empty;
    #endregion


    #region Implementation of IGenericModule

    /// <summary>
    /// The module key, used to activate or deactivate the module on the commandline
    /// </summary>
    public override string Key => "sendtelegram";

    /// <inheritdoc />
    public override IReadOnlyCollection<string> ActivatingOptions => [OPTION_CHANNEL];

    /// <summary>
    /// A localized string describing the module with a friendly name
    /// </summary>
    public override string DisplayName => Strings.SendTelegramMessage.DisplayName;

    /// <summary>
    /// A localized description of the module
    /// </summary>
    public override string Description => Strings.SendTelegramMessage.Description;

    /// <summary>
    /// A boolean value that indicates if the module should always be loaded.
    /// If true, the  user can choose to not load the module by entering the appropriate commandline option.
    /// If false, the user can choose to load the module by entering the appropriate commandline option.
    /// </summary>
    public override bool LoadAsDefault => true;

    /// <summary>
    /// Gets a list of supported commandline arguments
    /// </summary>
    public override IList<ICommandLineArgument> SupportedCommands =>
    [
        new CommandLineArgument(OPTION_CHANNEL, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramChannelShort, Strings.SendTelegramMessage.SendTelegramChannelLong),
        new CommandLineArgument(OPTION_MESSAGE, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramMessageShort, WithTemplateDescription(Strings.SendTelegramMessage.SendTelegramMessageLong), DEFAULT_BODY),
        new CommandLineArgument(OPTION_EXTRA_PARAMETERS, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramExtraParametersShort, Strings.SendTelegramMessage.SendTelegramExtraParametersLong),
        new CommandLineArgument(OPTION_BOTID, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramBotIdShort, Strings.SendTelegramMessage.SendTelegramBotIdLong),
        new CommandLineArgument(OPTION_APIKEY, CommandLineArgument.ArgumentType.Password, Strings.SendTelegramMessage.SendTelegramApiKeyShort, Strings.SendTelegramMessage.SendTelegramApiKeyLong),
        new CommandLineArgument(OPTION_SENDLEVEL, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramLevelShort, Strings.SendTelegramMessage.SendTelegramlevelLong(ParsedResultType.Success.ToString(), ParsedResultType.Warning.ToString(), ParsedResultType.Error.ToString(), ParsedResultType.Fatal.ToString(), "All"), DEFAULT_LEVEL, null, Enum.GetNames(typeof(ParsedResultType)).Union(new string[] { "All" } ).ToArray()),
        new CommandLineArgument(OPTION_SENDALL, CommandLineArgument.ArgumentType.Boolean, Strings.SendTelegramMessage.SendTelegramManyOperationShort, Strings.SendTelegramMessage.SendTelegramManyOperationLong),
        new CommandLineArgument(OPTION_SEND_OPERATIONS, CommandLineArgument.ArgumentType.Flags, Strings.ReportHelper.OptionOperationsShort, Strings.ReportHelper.OptionOperationsLong, DEFAULT_OPERATIONS, null, ValidOperationNames),
        new CommandLineArgument(OPTION_LOG_LEVEL, CommandLineArgument.ArgumentType.Enumeration, Strings.ReportHelper.OptionLoglevelShort, Strings.ReportHelper.OptionLoglevelLong, DEFAULT_LOG_LEVEL.ToString(), null, Enum.GetNames(typeof(Logging.LogMessageType))),
        new CommandLineArgument(OPTION_LOG_FILTER, CommandLineArgument.ArgumentType.String, Strings.ReportHelper.OptionLogfilterShort, Strings.ReportHelper.OptionLogfilterLong),
        new CommandLineArgument(OPTION_MAX_LOG_LINES, CommandLineArgument.ArgumentType.Integer, Strings.ReportHelper.OptionmaxloglinesShort, Strings.ReportHelper.OptionmaxloglinesLong, DEFAULT_LOGLINES.ToString()),
        new CommandLineArgument(OPTION_RESULT_FORMAT, CommandLineArgument.ArgumentType.Enumeration, Strings.ReportHelper.ResultFormatShort, Strings.ReportHelper.ResultFormatLong(Enum.GetNames(typeof(ResultExportFormat))), DEFAULT_EXPORT_FORMAT.ToString(), null, Enum.GetNames(typeof(ResultExportFormat))),
        ResultTemplateArgument,
        new CommandLineArgument(OPTION_TOPICID, CommandLineArgument.ArgumentType.String, Strings.SendTelegramMessage.SendTelegramTopicShort, Strings.SendTelegramMessage.SendTelegramTopicLong),
    ];

    protected override string SubjectOptionName => OPTION_MESSAGE;
    protected override string BodyOptionName => OPTION_MESSAGE;
    protected override string ActionLevelOptionName => OPTION_SENDLEVEL;
    protected override string ActionOnAnyOperationOptionName => OPTION_SENDALL;
    protected override string ActionOnOperationsOptionName => OPTION_SEND_OPERATIONS;
    protected override string LogLevelOptionName => OPTION_LOG_LEVEL;
    protected override string LogFilterOptionName => OPTION_LOG_FILTER;
    protected override string LogLinesOptionName => OPTION_MAX_LOG_LINES;
    protected override string ResultFormatOptionName => OPTION_RESULT_FORMAT;
    protected override string ResultTemplateOptionName => OPTION_RESULT_TEMPLATE;
    protected override string ExtraDataOptionName => OPTION_EXTRA_PARAMETERS;

    /// <summary>
    /// The server username
    /// </summary>
    private string? m_botid;
    /// <summary>
    /// The server password
    /// </summary>
    private string? m_apikey;
    /// <summary>
    /// The Telegram ChannelID
    /// </summary>
    private string m_channelId = "";
    /// <summary>
    /// The telegram TopicID
    /// </summary>
    private string? m_topicId;

    /// <summary>
    /// This method is the interception where the module can interact with the execution environment and modify the settings.
    /// </summary>
    /// <param name="commandlineOptions">A set of commandline options passed to Duplicati</param>
    protected override bool ConfigureModule(IDictionary<string, string?> commandlineOptions)
    {
        //We need at least a recipient
        commandlineOptions.TryGetValue(OPTION_CHANNEL, out var channelId);
        if (string.IsNullOrEmpty(channelId))
            return false;
        m_channelId = channelId;

        commandlineOptions.TryGetValue(OPTION_BOTID, out m_botid);
        commandlineOptions.TryGetValue(OPTION_APIKEY, out m_apikey);
        commandlineOptions.TryGetValue(OPTION_TOPICID, out m_topicId);

        return true;
    }

    #endregion

    #region Implementation of ITestMessageModule

    /// <inheritdoc />
    public async Task SendTestMessageAsync(IReadOnlyDictionary<string, string?> options, CancellationToken cancellationToken)
    {
        var commandlineOptions = options
            .Where(x => x.Value != null)
            .ToDictionary(x => x.Key, x => x.Value, StringComparer.OrdinalIgnoreCase);

        if (!ConfigureModule(commandlineOptions))
            throw new UserInformationException(Strings.SendTelegramMessage.MissingOption(OPTION_CHANNEL), "SendTelegramMissingChannel");
        if (string.IsNullOrWhiteSpace(m_botid))
            throw new UserInformationException(Strings.SendTelegramMessage.MissingOption(OPTION_BOTID), "SendTelegramMissingBotId");
        if (string.IsNullOrWhiteSpace(m_apikey))
            throw new UserInformationException(Strings.SendTelegramMessage.MissingOption(OPTION_APIKEY), "SendTelegramMissingApiKey");

        string response;
        try
        {
            response = await PostMessageAsync(m_botid, m_apikey, Strings.SendTelegramMessage.TestMessage, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(Strings.SendTelegramMessage.TestMessageTimeout(RequestTimeout));
        }

        if (!IsAccepted(response))
            throw new UserInformationException(Strings.SendTelegramMessage.TestMessageRejected(GetDescription(response)), "SendTelegramRejected");
    }

    /// <summary>
    /// Checks if Telegram accepted the message
    /// </summary>
    /// <param name="response">The response from Telegram</param>
    /// <returns>True if the response says the message was sent</returns>
    private static bool IsAccepted(string response)
        => response.Contains("\"ok\":true", StringComparison.Ordinal);

    /// <summary>
    /// Gets the reason Telegram gives for refusing a message, such as "Unauthorized" for a wrong token
    /// </summary>
    /// <param name="response">The response from Telegram</param>
    /// <returns>The reason, or the response itself if it has none</returns>
    private static string GetDescription(string response)
    {
        try
        {
            using var doc = JsonDocument.Parse(response);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("description", out var description)
                && description.ValueKind == JsonValueKind.String)
                return description.GetString() ?? response;
        }
        catch (JsonException)
        {
        }

        return response;
    }

    #endregion

    /// <inheritdoc />
    protected override string ReplaceTemplate(string input, object? result, Exception? exception, bool subjectline)
    {
        // No need to do the expansion as we throw away the result
        return subjectline ? string.Empty : base.ReplaceTemplate(input, result, exception, subjectline);
    }

    /// <summary>
    /// Sends message to telegram
    /// </summary>
    /// <param name="subject">Header to add to message</param>
    /// <param name="body">Body of message</param>
    protected override void SendMessage(string subject, string body)
        // The process may exit once the report module returns, so wait for the report to be sent
        => SendMessageAsync(subject, body).Await();

    /// <summary>
    /// Sends the message to telegram, in as many parts as needed
    /// </summary>
    /// <param name="subject">Header to add to message</param>
    /// <param name="body">Body of message</param>
    private async Task SendMessageAsync(string subject, string body)
    {
        try
        {
            if (string.IsNullOrEmpty(body))
                return;

            // Combine subject and body
            body = string.Join(Environment.NewLine, subject, body);

            // Split message into chunks if needed
            var messages = SplitMessage(body);

            // Send all chunks sequentially. When Telegram does not answer in time, the
            // remaining parts would wait just as long each, so they are not sent
            for (var i = 0; i < messages.Length; i++)
            {
                if (await SendMessageChunk(messages[i], i + 1, messages.Length).ConfigureAwait(false))
                    continue;

                if (i + 1 < messages.Length)
                    Logging.Log.WriteWarningMessage(LOGTAG, "telegramSendError", null,
                        "Telegram did not answer in time, so the remaining {0} of {1} parts were not sent",
                        messages.Length - i - 1, messages.Length);
                break;
            }
        }
        catch (Exception e)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "telegramSendError", e,
                "Failed to process message for telegram: {0}", e.Message);
        }
    }

    /// <summary>
    /// Splits a message that is too long for one Telegram message into parts that leave room
    /// for the "Part n/total:" line. A part never ends between the two halves of a surrogate pair,
    /// which would turn the character into two replacement characters when it is sent.
    /// </summary>
    /// <param name="body">The message</param>
    /// <returns>The parts, or the message itself when it fits</returns>
    private static string[] SplitMessage(string body)
    {
        if (body.Length <= TELEGRAM_MAX_LENGTH)
            return [body];

        var parts = new List<string>();
        for (var start = 0; start < body.Length;)
        {
            var length = Math.Min(TELEGRAM_CHUNK_LENGTH, body.Length - start);
            if (start + length < body.Length && char.IsHighSurrogate(body[start + length - 1]))
                length--;

            parts.Add(body.Substring(start, length));
            start += length;
        }

        return parts.ToArray();
    }

    /// <summary>
    /// Sends the message/partial message to telegram
    /// </summary>
    /// <param name="message">body or partial body to send</param>
    /// <param name="partNumber">Part number</param>
    /// <param name="totalParts">Total parts in the original message</param>
    /// <returns>False if Telegram did not answer in time, true otherwise</returns>
    private async Task<bool> SendMessageChunk(string message, int partNumber, int totalParts)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(m_botid))
                throw new Exception("Telegram Bot ID is required and not set");
            if (string.IsNullOrWhiteSpace(m_apikey))
                throw new Exception("Telegram API Key is required and not set");

            var responseContent = await PostMessageAsync(m_botid, m_apikey, totalParts > 1
                ? $"Part {partNumber}/{totalParts}:\n{message}"
                : message, CancellationToken.None).ConfigureAwait(false);

            if (!IsAccepted(responseContent))
                Logging.Log.WriteWarningMessage(LOGTAG, "telegramSendError", null,
                    "Failed to send to telegram messages part {0}/{1}: {2}",
                    partNumber, totalParts, responseContent);
        }
        catch (OperationCanceledException e)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "telegramSendError", e,
                "Telegram did not answer part {0}/{1} within {2}",
                partNumber, totalParts, RequestTimeout);
            return false;
        }
        catch (Exception e)
        {
            Logging.Log.WriteWarningMessage(LOGTAG, "telegramSendError", e,
                "Failed to send to telegram messages part {0}/{1}: {2}",
                partNumber, totalParts, e.Message);
        }

        return true;
    }

    /// <summary>
    /// Sends one message to Telegram
    /// </summary>
    /// <param name="botId">The validated bot ID</param>
    /// <param name="apiKey">The validated API key</param>
    /// <param name="text">The text of the message</param>
    /// <param name="cancellationToken">Stops waiting for Telegram</param>
    /// <returns>The response from Telegram</returns>
    private async Task<string> PostMessageAsync(string botId, string apiKey, string text, CancellationToken cancellationToken)
    {
        var url = $"https://api.telegram.org/bot{Uri.EscapeDataString(botId)}:{Uri.EscapeDataString(apiKey)}/sendMessage";

        // The message goes in the body, as the Bot API allows, so the length of the URL does not grow with the report
        var fields = new List<KeyValuePair<string, string>>
        {
            new("chat_id", m_channelId),
            new("text", text)
        };
        if (!string.IsNullOrWhiteSpace(m_topicId))
            fields.Add(new("message_thread_id", m_topicId));

        using var timeoutToken = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutToken.CancelAfter(RequestTimeout);

        using var client = HttpClientHelper.CreateClient();
        client.Timeout = Timeout.InfiniteTimeSpan;
        using var content = new FormUrlEncodedContent(fields);
        using var response = await client.PostAsync(url, content, timeoutToken.Token).ConfigureAwait(false);
        return await response.Content.ReadAsStringAsync(timeoutToken.Token).ConfigureAwait(false);
    }
}
