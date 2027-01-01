// Copyright (c) 2026 Duplicati Inc. All rights reserved.

using System.Net;
using System.Text.Json;
using Duplicati.Library.Interface;
using Duplicati.Library.Logging;
using Duplicati.Proprietary.GoogleWorkspace.SourceItems;
using Google;
using Google.Apis.Requests;

namespace Duplicati.Proprietary.GoogleWorkspace;

/// <summary>
/// Recognizes the errors Google returns, both the ones that mean a Workspace service is
/// switched off for the user being impersonated, and the ones that pass on their own and
/// should be retried.
/// </summary>
/// <remarks>
/// An administrator may turn Calendar, Tasks or Gmail off for an organizational unit, and
/// archived or suspended accounts lose most services. None of that is an error of the backup,
/// so the service is skipped for that user instead of producing a warning.
///
/// Rate limits are reported inconsistently across the Google APIs. Gmail answers a per-user
/// quota overrun with 403 Forbidden and a reason of <c>rateLimitExceeded</c> or
/// <c>userRateLimitExceeded</c>, other services use 429 Too Many Requests, and the newer
/// error format carries the reason in <c>details</c> as <c>RATE_LIMIT_EXCEEDED</c> next to a
/// status of <c>RESOURCE_EXHAUSTED</c>. All of them refill within a minute, so a request that
/// hit one succeeds when repeated after a pause. A daily quota does not refill for hours, so
/// repeating the request cannot help, and it is deliberately not retried.
/// </remarks>
internal static class GoogleServiceErrors
{
    /// <summary>
    /// The log tag for this class.
    /// </summary>
    private static readonly string LOGTAG = Log.LogTagFromType(typeof(GoogleServiceErrors));

    /// <summary>
    /// The reasons Drive attaches to a 403 that means the content exists but is not handed
    /// out to the authenticated user: a revision of a file the user can only read, a file
    /// whose owner turned off download for viewers, or a file Drive flagged as abusive.
    /// </summary>
    private static readonly HashSet<string> CONTENT_NOT_DOWNLOADABLE_REASONS = new(StringComparer.OrdinalIgnoreCase)
    {
        "cannotDownloadRevision",
        "cannotDownloadFile",
        "cannotDownloadAbusiveFile"
    };

    /// <summary>
    /// The reasons Drive attaches to a 403 that refuses an export through <c>Files.Export</c>
    /// for its size.
    /// </summary>
    private static readonly HashSet<string> EXPORT_SIZE_LIMIT_REASONS = new(StringComparer.OrdinalIgnoreCase)
    {
        "exportSizeLimitExceeded"
    };

    /// <summary>
    /// The reasons Google attaches to a rate limit that refills within a minute.
    /// </summary>
    private static readonly HashSet<string> RATE_LIMIT_REASONS = new(StringComparer.OrdinalIgnoreCase)
    {
        "rateLimitExceeded",
        "userRateLimitExceeded",
        "quotaExceeded",
        "RATE_LIMIT_EXCEEDED",
        "RESOURCE_EXHAUSTED"
    };

    /// <summary>
    /// The reasons Google attaches to a daily quota, which does not refill for hours.
    /// </summary>
    private static readonly HashSet<string> DAILY_LIMIT_REASONS = new(StringComparer.OrdinalIgnoreCase)
    {
        "dailyLimitExceeded",
        "dailyLimitExceededUnreg"
    };

    /// <summary>
    /// Determines whether the exception means that the given service is not available for
    /// the impersonated user. Only positively identified signatures match, so that missing
    /// scopes, APIs not enabled in the project, and other configuration errors still surface
    /// as warnings.
    /// </summary>
    /// <param name="ex">The exception thrown by the first listing call of the service.</param>
    /// <param name="type">The user service that was being enumerated.</param>
    /// <returns><c>true</c> if the service is switched off for the user; otherwise <c>false</c>.</returns>
    public static bool IsServiceNotAvailableForUser(Exception ex, SourceItemType type)
    {
        if (ex is not GoogleApiException gex)
            return false;

        var reasons = gex.Error?.Errors?.Select(e => e.Reason ?? "") ?? [];
        var message = gex.Message ?? "";

        return type switch
        {
            // Calendar answers with 403 "notACalendarUser" when the service is off for the user.
            SourceItemType.UserCalendar => gex.HttpStatusCode == HttpStatusCode.Forbidden
                && (reasons.Contains("notACalendarUser", StringComparer.OrdinalIgnoreCase)
                    || message.Contains("must be signed up for Google Calendar", StringComparison.OrdinalIgnoreCase)),

            // Gmail answers with 400 "failedPrecondition" and "Mail service not enabled".
            SourceItemType.UserGmail => gex.HttpStatusCode == HttpStatusCode.BadRequest
                && message.Contains("Mail service not enabled", StringComparison.OrdinalIgnoreCase),

            // Tasks answers with a plain 404 when listing the task lists of a user without the
            // service. A user always has a default list, so 404 on the listing cannot mean
            // anything else.
            SourceItemType.UserTasks => gex.HttpStatusCode == HttpStatusCode.NotFound,

            _ => false
        };
    }

    /// <summary>
    /// Whether a Gmail history request was refused because the stored history id is too old.
    /// Gmail answers a stale or unknown history id with 404.
    /// </summary>
    /// <param name="ex">The exception thrown by the history request</param>
    /// <returns><c>true</c> if the mailbox must be listed in full</returns>
    public static bool IsGmailHistoryExpired(Exception ex)
        => ex is GoogleApiException { HttpStatusCode: HttpStatusCode.NotFound };

    /// <summary>
    /// Whether a Drive changes request refused the stored page token. Drive answers a token
    /// it cannot read with 400 and one it no longer knows with 404; the caller reports the
    /// status and lists the drive in full. A 403, which means access to the drive was lost,
    /// is not a rejection: listing in full would fail the same way, so the walk fails and the
    /// token is held back instead.
    /// </summary>
    /// <param name="ex">The exception thrown by the changes request</param>
    /// <returns><c>true</c> if the drive must be listed in full</returns>
    public static bool IsDriveChangesTokenRejected(Exception ex)
        => ex is GoogleApiException { HttpStatusCode: HttpStatusCode.BadRequest or HttpStatusCode.NotFound };

    /// <summary>
    /// Whether an upload that asked Drive to convert the content to a Google file may have
    /// failed because of the conversion. Drive does not document one status for this: a
    /// file it cannot read is answered with 400, one over the size limit of the conversion
    /// with 400 or 413, and a conversion that breaks down with a 5xx, which gets here when
    /// the retries of <see cref="GoogleRetryHandler"/> are used up. These are all taken
    /// for the conversion, as the upload that follows without it fails the same way if the
    /// cause was another. A 401, 403, 404 or 429 is about access, quota, the target folder
    /// or the request rate, and a failure without a response is about the connection;
    /// none of them is helped by leaving the conversion out.
    /// </summary>
    /// <param name="ex">The exception the upload failed with</param>
    /// <returns><c>true</c> if the content should be uploaded again without conversion</returns>
    public static bool IsDriveConversionRefused(Exception? ex)
        => ex is GoogleApiException { HttpStatusCode: HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge or >= HttpStatusCode.InternalServerError };

    /// <summary>
    /// Whether a Calendar events request refused the stored sync token, which Calendar
    /// reports with 410 Gone
    /// </summary>
    /// <param name="ex">The exception thrown by the events request</param>
    /// <returns><c>true</c> if the calendar must be listed in full</returns>
    public static bool IsCalendarSyncTokenExpired(Exception ex)
        => ex is GoogleApiException { HttpStatusCode: HttpStatusCode.Gone };

    /// <summary>
    /// Whether a People connections request refused the stored sync token, which the People
    /// API reports with 400 and the reason <c>EXPIRED_SYNC_TOKEN</c>
    /// </summary>
    /// <param name="ex">The exception thrown by the connections request</param>
    /// <returns><c>true</c> if the contacts must be listed in full</returns>
    public static bool IsPeopleSyncTokenExpired(Exception ex)
    {
        if (ex is not GoogleApiException { HttpStatusCode: HttpStatusCode.BadRequest } gex)
            return false;

        var reasons = gex.Error?.Errors?.Select(e => e.Reason ?? "") ?? [];
        if (reasons.Contains("EXPIRED_SYNC_TOKEN", StringComparer.OrdinalIgnoreCase))
            return true;

        var (bodyReasons, bodyMessage) = ParseErrorBody(gex.Error?.ErrorResponseContent);
        return bodyReasons.Contains("EXPIRED_SYNC_TOKEN", StringComparer.OrdinalIgnoreCase)
            || (gex.Message ?? "").Contains("EXPIRED_SYNC_TOKEN", StringComparison.OrdinalIgnoreCase)
            || (bodyMessage ?? "").Contains("EXPIRED_SYNC_TOKEN", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether a download was refused because the authenticated user is not allowed the
    /// content: Drive answers 403 with one of the <see cref="CONTENT_NOT_DOWNLOADABLE_REASONS"/>.
    /// The reason is read from the structured errors, from the raw body, and from the
    /// message, which is where the media endpoints' array-wrapped error document ends up.
    /// </summary>
    /// <param name="ex">The exception thrown by the download</param>
    /// <returns><c>true</c> if the user is not allowed the content</returns>
    public static bool IsContentNotDownloadable(Exception ex)
        => FindForbiddenReason(ex, CONTENT_NOT_DOWNLOADABLE_REASONS) != null;

    /// <summary>
    /// Whether an export was refused because the exported document would be larger than
    /// <c>Files.Export</c> hands out: Drive answers 403 with the reason
    /// <c>exportSizeLimitExceeded</c>. The export links Drive lists for the file do not
    /// have that limit.
    /// </summary>
    /// <param name="ex">The exception thrown by the export</param>
    /// <returns><c>true</c> if the export is too large for <c>Files.Export</c></returns>
    public static bool IsExportSizeLimitExceeded(Exception ex)
        => FindForbiddenReason(ex, EXPORT_SIZE_LIMIT_REASONS) != null;

    /// <summary>
    /// Finds which of the given reasons a 403 from Google carries, read from the structured
    /// errors, from the raw body, and from the message, which is where the media endpoints'
    /// array-wrapped error document ends up.
    /// </summary>
    /// <param name="ex">The exception thrown by the request</param>
    /// <param name="candidates">The reasons to look for</param>
    /// <returns>The reason found, as spelled in <paramref name="candidates"/>, or <c>null</c> if the exception is not a 403 with one of them</returns>
    private static string? FindForbiddenReason(Exception ex, HashSet<string> candidates)
    {
        if (ex is not GoogleApiException { HttpStatusCode: HttpStatusCode.Forbidden } gex)
            return null;

        var reasons = (gex.Error?.Errors ?? []).Select(e => e.Reason ?? "")
            .Concat(ParseErrorBody(gex.Error?.ErrorResponseContent).Reasons);
        foreach (var reason in reasons)
            if (candidates.TryGetValue(reason, out var known))
                return known;

        var message = gex.Message ?? "";
        return candidates.FirstOrDefault(r => message.Contains(r, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Describes why Drive refused content, in words that tell the user what must change for
    /// the content to be backed up
    /// </summary>
    /// <param name="reason">The reason Drive gave, one of <see cref="CONTENT_NOT_DOWNLOADABLE_REASONS"/></param>
    /// <returns>The description, which starts with the reason Drive gave</returns>
    private static string DescribeRefusal(string reason)
        => reason switch
        {
            "cannotDownloadFile" => Strings.CannotDownloadFileReason(reason),
            "cannotDownloadAbusiveFile" => Strings.CannotDownloadAbusiveFileReason(reason),
            "cannotDownloadRevision" => Strings.CannotDownloadRevisionReason(reason),
            _ => reason
        };

    /// <summary>
    /// Whether a download was refused because Google no longer has the content: a media
    /// request that answers 404 for an item the listing reported moments before, such as a
    /// revision Drive purged after listing it.
    /// </summary>
    /// <param name="ex">The exception thrown by the download</param>
    /// <returns><c>true</c> if the content is gone</returns>
    public static bool IsContentGone(Exception ex)
        => ex is GoogleApiException { HttpStatusCode: HttpStatusCode.NotFound };

    /// <summary>
    /// Turns a refusal to hand out content into the exception the backup engine already
    /// classifies, so the warning names the cause in one line instead of printing Google's
    /// error document, and the detail goes to the verbose log. A refusal for a user who is
    /// not allowed the content becomes a <see cref="SourceEntryAccessDeniedException"/>, which
    /// carries the reason Drive gave into the warning; content
    /// Google no longer has becomes a <see cref="FileNotFoundException"/>. Any other failure
    /// is returned as it is.
    /// </summary>
    /// <param name="ex">The exception thrown by the download</param>
    /// <param name="description">What was downloaded, for the messages</param>
    /// <returns>The exception to throw in place of <paramref name="ex"/></returns>
    public static Exception AsContentRefusal(Exception ex, string description)
    {
        var refusal = FindForbiddenReason(ex, CONTENT_NOT_DOWNLOADABLE_REASONS);
        if (refusal != null)
        {
            Log.WriteVerboseMessage(LOGTAG, "ContentNotDownloadable", ex, Strings.ContentNotDownloadable(description, ex.Message));
            return new SourceEntryAccessDeniedException(Strings.ContentNotDownloadable(description, ex.Message), DescribeRefusal(refusal), ex);
        }

        if (IsContentGone(ex))
        {
            Log.WriteVerboseMessage(LOGTAG, "ContentGone", ex, Strings.ContentGone(description, ex.Message));
            return new FileNotFoundException(Strings.ContentGone(description, ex.Message), ex);
        }

        return ex;
    }

    /// <summary>
    /// Turns a refusal to hand out a revision into a <see cref="SourceEntrySkippedException"/>,
    /// so the backup leaves the revision out with an information message and change tracking
    /// does not hold the drive back for it. A revision is a copy of the file's past; Drive
    /// hands it only to editors of the file and purges old ones, and neither is a problem
    /// of the backup, which still has the file itself. Any other failure is returned as it is.
    /// </summary>
    /// <param name="ex">The exception thrown by the download</param>
    /// <param name="description">What was downloaded, for the messages</param>
    /// <returns>The exception to throw in place of <paramref name="ex"/></returns>
    public static Exception AsRevisionRefusal(Exception ex, string description)
    {
        if (IsContentNotDownloadable(ex))
        {
            Log.WriteVerboseMessage(LOGTAG, "ContentNotDownloadable", ex, Strings.ContentNotDownloadable(description, ex.Message));
            return new SourceEntrySkippedException(Strings.ContentNotDownloadable(description, ex.Message), ex);
        }

        if (IsContentGone(ex))
        {
            Log.WriteVerboseMessage(LOGTAG, "ContentGone", ex, Strings.ContentGone(description, ex.Message));
            return new SourceEntrySkippedException(Strings.ContentGone(description, ex.Message), ex);
        }

        return ex;
    }

    /// <summary>
    /// Determines whether a failed response is worth repeating after a pause: a server error,
    /// an explicit 429, or a 403 that carries one of Google's rate limit signatures. A daily
    /// quota is never retried, whatever status code it arrives with.
    /// </summary>
    /// <param name="statusCode">The HTTP status code of the response.</param>
    /// <param name="reasons">The reason codes found in the error body, if any.</param>
    /// <param name="message">The error message found in the error body, if any.</param>
    /// <returns><c>true</c> if the request should be retried; otherwise <c>false</c>.</returns>
    public static bool IsRetryable(HttpStatusCode statusCode, IEnumerable<string> reasons, string? message)
    {
        var reasonList = reasons.Where(r => !string.IsNullOrEmpty(r)).ToList();
        message ??= "";

        if (reasonList.Any(DAILY_LIMIT_REASONS.Contains) || message.Contains("per day", StringComparison.OrdinalIgnoreCase))
            return false;

        if (statusCode == HttpStatusCode.TooManyRequests || (int)statusCode >= 500)
            return true;

        if (statusCode != HttpStatusCode.Forbidden)
            return false;

        return reasonList.Any(RATE_LIMIT_REASONS.Contains)
            || message.Contains("Quota exceeded", StringComparison.OrdinalIgnoreCase)
            || message.Contains("rate limit exceeded", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether an error reported for one request inside a batch is worth repeating
    /// after a pause. The batch itself returns 200, so these errors never reach the HTTP
    /// retry handler and have to be inspected here.
    /// </summary>
    /// <param name="error">The error reported for the individual request.</param>
    /// <returns><c>true</c> if the request should be retried; otherwise <c>false</c>.</returns>
    public static bool IsRetryable(RequestError error)
    {
        var reasons = (error.Errors ?? []).Select(e => e.Reason ?? "").ToList();
        var message = error.Message;

        // The batch parser only fills the structured fields for the legacy error format;
        // fall back to the raw body for the status and details of the newer one.
        if (reasons.Count == 0 && !string.IsNullOrEmpty(error.ErrorResponseContent))
        {
            var (bodyReasons, bodyMessage) = ParseErrorBody(error.ErrorResponseContent);
            reasons = bodyReasons.ToList();
            message ??= bodyMessage;
        }

        return IsRetryable((HttpStatusCode)error.Code, reasons, message);
    }

    /// <summary>
    /// Extracts the reason codes and the message from a Google error body. Both the legacy
    /// format (<c>error.errors[].reason</c>) and the newer one (<c>error.status</c> and
    /// <c>error.details[].reason</c>) are read. A body that is not JSON is returned as the
    /// message, so that text matching still has something to work on.
    /// </summary>
    /// <param name="body">The response body, or <c>null</c> if there was none.</param>
    /// <returns>The reasons found, and the message if any.</returns>
    public static (IReadOnlyList<string> Reasons, string? Message) ParseErrorBody(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return ([], null);

        var reasons = new List<string>();
        string? message = null;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("error", out var error))
                return ([], body);

            if (error.ValueKind == JsonValueKind.String)
                return ([], error.GetString());

            if (error.ValueKind != JsonValueKind.Object)
                return ([], body);

            if (error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String)
                message = messageElement.GetString();

            if (error.TryGetProperty("status", out var statusElement) && statusElement.ValueKind == JsonValueKind.String)
                reasons.Add(statusElement.GetString() ?? "");

            foreach (var listName in new[] { "errors", "details" })
            {
                if (!error.TryGetProperty(listName, out var list) || list.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var item in list.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                        reasons.Add(reason.GetString() ?? "");
            }
        }
        catch (JsonException)
        {
            return ([], body);
        }

        return (reasons.Where(r => !string.IsNullOrEmpty(r)).ToList(), message);
    }
}
