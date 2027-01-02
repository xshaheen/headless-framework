// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Checks;
using Headless.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// The Notifications module's reads at <c>{base}/api/notifications</c>: per-status counts, a keyset-paginated send
/// list, and one send's detail. Every route reads through <see cref="INotificationLedgerInspector"/> and the module
/// maps no route that writes or resends.
/// </summary>
/// <remarks>
/// Every query filter is validated upfront against <see cref="NotificationFieldLimits"/> and portable-key rules so bad
/// input answers 400 naming its query field. Any store failure answers 503 with a fixed message and is logged, so no
/// SQL, connection details, or keys reach the response.
/// </remarks>
internal sealed class NotificationsEndpoints(
    INotificationLedgerInspector inspector,
    ILogger<NotificationsEndpoints> logger
)
{
    internal const string Unavailable = "The notification ledger store is unavailable.";

    private const int _DefaultLimit = 50;
    private const int _MaxLimit = 200;

    private readonly INotificationLedgerInspector _inspector = Argument.IsNotNull(inspector);
    private readonly ILogger<NotificationsEndpoints> _logger = Argument.IsNotNull(logger);

    public void Map(DashboardModuleEndpoints endpoints)
    {
        var routes = endpoints.Routes;

        routes.MapGet("/counts", _CountsAsync);
        routes.MapGet("/sends", _SendsAsync);
        routes.MapGet("/sends/{id}", _SendAsync);
    }

    private async Task<
        Results<JsonHttpResult<NotificationCountsView>, ValidationProblem, ProblemHttpResult>
    > _CountsAsync(
        string? scope,
        string? tenant,
        string? eventId,
        string? notificationType,
        string? channel,
        string? recipientKind,
        string? recipientId,
        string? referenceKind,
        string? referenceId,
        string? createdFrom,
        string? createdBefore,
        string? locale,
        string? deliveryStatus,
        CancellationToken cancellationToken
    )
    {
        // Counts deliberately omit sendStatus so the stat strip and status chips keep showing all statuses while one
        // status filter is selected.
        if (
            _TryBuildQuery(
                scope,
                tenant,
                eventId,
                notificationType,
                channel,
                recipientKind,
                recipientId,
                referenceKind,
                referenceId,
                createdFrom,
                createdBefore,
                locale,
                sendStatus: null,
                deliveryStatus,
                out var query
            ) is
            { } problem
        )
        {
            return problem;
        }

        try
        {
            var counts = await _inspector.CountAsync(query, cancellationToken).ConfigureAwait(false);

            return TypedResults.Json(
                NotificationCountsView.From(counts),
                NotificationsDashboardJsonContext.Default.NotificationCountsView
            );
        }
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
        {
            return _StoreFailed(exception, "counts");
        }
    }

    private async Task<Results<JsonHttpResult<NotificationSendList>, ValidationProblem, ProblemHttpResult>> _SendsAsync(
        string? scope,
        string? tenant,
        string? eventId,
        string? notificationType,
        string? channel,
        string? recipientKind,
        string? recipientId,
        string? referenceKind,
        string? referenceId,
        string? createdFrom,
        string? createdBefore,
        string? locale,
        string? sendStatus,
        string? deliveryStatus,
        string? after,
        string? limit,
        CancellationToken cancellationToken
    )
    {
        if (
            _TryBuildQuery(
                scope,
                tenant,
                eventId,
                notificationType,
                channel,
                recipientKind,
                recipientId,
                referenceKind,
                referenceId,
                createdFrom,
                createdBefore,
                locale,
                sendStatus,
                deliveryStatus,
                out var query
            ) is
            { } problem
        )
        {
            return problem;
        }

        NotificationLedgerPosition? position = null;

        if (!string.IsNullOrEmpty(after) && !NotificationSendCursor.TryDecode(after, out position))
        {
            return DashboardValidation.Problem(
                "after",
                DashboardValidation.FormatRule,
                "after is not a cursor this list returned."
            );
        }

        if (!_TryParseLimit(limit, out var pageSize))
        {
            return DashboardValidation.Problem(
                "limit",
                DashboardValidation.FormatRule,
                "limit must be a whole number."
            );
        }

        try
        {
            var page = await _inspector.ListAsync(query, position, pageSize, cancellationToken).ConfigureAwait(false);

            return TypedResults.Json(
                new NotificationSendList(
                    [.. page.Items.Select(NotificationSendView.From)],
                    page.Next is null ? null : NotificationSendCursor.Encode(page.Next)
                ),
                NotificationsDashboardJsonContext.Default.NotificationSendList
            );
        }
        catch (ArgumentException exception)
            when (position is not null && string.Equals(exception.ParamName, "after", StringComparison.Ordinal))
        {
            return DashboardValidation.Problem("after", DashboardValidation.InvalidRule, exception.Message);
        }
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
        {
            return _StoreFailed(exception, "sends");
        }
    }

    private async Task<Results<JsonHttpResult<NotificationSendView>, ValidationProblem, ProblemHttpResult>> _SendAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        if (!Guid.TryParse(id, out var sendId) || sendId == Guid.Empty)
        {
            return DashboardValidation.Problem(
                "id",
                DashboardValidation.FormatRule,
                "id must be a non-empty notification send GUID."
            );
        }

        try
        {
            if (await _inspector.GetByIdAsync(sendId, cancellationToken).ConfigureAwait(false) is not { } record)
            {
                return TypedResults.Problem(
                    detail: "No notification send with this id was found.",
                    statusCode: StatusCodes.Status404NotFound,
                    title: "Notification send not found"
                );
            }

            return TypedResults.Json(
                NotificationSendView.From(record),
                NotificationsDashboardJsonContext.Default.NotificationSendView
            );
        }
        catch (Exception exception) when (_IsStoreFailure(exception, cancellationToken))
        {
            return _StoreFailed(exception, "send");
        }
    }

    private static ValidationProblem? _TryBuildQuery(
        string? scope,
        string? tenant,
        string? eventId,
        string? notificationType,
        string? channel,
        string? recipientKind,
        string? recipientId,
        string? referenceKind,
        string? referenceId,
        string? createdFrom,
        string? createdBefore,
        string? locale,
        string? sendStatus,
        string? deliveryStatus,
        out NotificationLedgerQuery query
    )
    {
        query = new NotificationLedgerQuery();

        if (_ParseScope(scope, tenant, out var tenantFilter) is { } scopeProblem)
        {
            return scopeProblem;
        }

        if (_ValidateOptionalKey("eventId", eventId, NotificationFieldLimits.EventIdMaxLength) is { } eventIdProblem)
        {
            return eventIdProblem;
        }

        if (
            _ValidateOptionalKey(
                "notificationType",
                notificationType,
                NotificationFieldLimits.NotificationTypeMaxLength
            ) is
            { } typeProblem
        )
        {
            return typeProblem;
        }

        if (_ValidateOptionalKey("channel", channel, NotificationFieldLimits.ChannelMaxLength) is { } channelProblem)
        {
            return channelProblem;
        }

        if (
            _ValidateOptionalKey("recipientKind", recipientKind, NotificationFieldLimits.RecipientKindMaxLength) is
            { } kindProblem
        )
        {
            return kindProblem;
        }

        if (
            _ValidateOptionalKey("recipientId", recipientId, NotificationFieldLimits.RecipientIdMaxLength) is
            { } recipientIdProblem
        )
        {
            return recipientIdProblem;
        }

        if (_ParseReference(referenceKind, referenceId, out var reference) is { } referenceProblem)
        {
            return referenceProblem;
        }

        if (_ParseInstant("createdFrom", createdFrom, out var from) is { } fromProblem)
        {
            return fromProblem;
        }

        if (_ParseInstant("createdBefore", createdBefore, out var before) is { } beforeProblem)
        {
            return beforeProblem;
        }

        if (from >= before)
        {
            return DashboardValidation.Problem(
                "createdBefore",
                DashboardValidation.InvalidRule,
                "createdBefore must be later than createdFrom."
            );
        }

        if (_ValidateOptionalKey("locale", locale, NotificationFieldLimits.LocaleMaxLength) is { } localeProblem)
        {
            return localeProblem;
        }

        NotificationSendStatus? parsedSendStatus = null;

        if (!string.IsNullOrEmpty(sendStatus))
        {
            if (!DashboardValidation.TryParseEnumName<NotificationSendStatus>(sendStatus, out var status))
            {
                return DashboardValidation.Problem(
                    "sendStatus",
                    DashboardValidation.EnumRule,
                    "sendStatus must be Pending, Sent, Retrying, Failed, Unknown, Denied, or Cancelled."
                );
            }

            parsedSendStatus = status;
        }

        NotificationDeliveryStatus? parsedDeliveryStatus = null;

        if (!string.IsNullOrEmpty(deliveryStatus))
        {
            if (!DashboardValidation.TryParseEnumName<NotificationDeliveryStatus>(deliveryStatus, out var status))
            {
                return DashboardValidation.Problem(
                    "deliveryStatus",
                    DashboardValidation.EnumRule,
                    "deliveryStatus must be None, Queued, Sent, Delivered, Opened, Clicked, Failed, Bounced, or Complained."
                );
            }

            parsedDeliveryStatus = status;
        }

        query = new NotificationLedgerQuery
        {
            Tenant = tenantFilter,
            EventId = string.IsNullOrEmpty(eventId) ? null : eventId,
            NotificationType = string.IsNullOrEmpty(notificationType) ? null : notificationType,
            Channel = string.IsNullOrEmpty(channel) ? null : channel,
            RecipientKind = string.IsNullOrEmpty(recipientKind) ? null : recipientKind,
            RecipientId = string.IsNullOrEmpty(recipientId) ? null : recipientId,
            Reference = reference,
            CreatedFrom = from,
            CreatedBefore = before,
            Locale = string.IsNullOrEmpty(locale) ? null : locale,
            SendStatus = parsedSendStatus,
            DeliveryStatus = parsedDeliveryStatus,
        };

        return null;
    }

    private static ValidationProblem? _ParseReference(string? kind, string? id, out NotificationReference? reference)
    {
        reference = null;

        if (string.IsNullOrEmpty(kind) && string.IsNullOrEmpty(id))
        {
            return null;
        }

        if (string.IsNullOrEmpty(kind) || string.IsNullOrEmpty(id))
        {
            var missing = string.IsNullOrEmpty(kind) ? "referenceKind" : "referenceId";

            return DashboardValidation.Problem(
                missing,
                DashboardValidation.RequiredRule,
                $"{missing} is required, because referenceKind and referenceId name one record together."
            );
        }

        if (
            (
                _ValidateKey("referenceKind", kind, NotificationFieldLimits.ReferenceKindMaxLength)
                ?? _ValidateKey("referenceId", id, NotificationFieldLimits.ReferenceIdMaxLength)
            ) is
            { } problem
        )
        {
            return problem;
        }

        reference = new NotificationReference(kind, id);

        return null;
    }

    private static ValidationProblem? _ParseInstant(string field, string? value, out DateTimeOffset? instant)
    {
        instant = null;

        if (string.IsNullOrEmpty(value))
        {
            return null;
        }

        if (
            !DateTimeOffset.TryParseExact(
                value,
                "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal,
                out var parsed
            )
        )
        {
            return DashboardValidation.Problem(
                field,
                DashboardValidation.FormatRule,
                $"{field} must be an ISO 8601 time such as 2026-11-27T10:00:00Z."
            );
        }

        instant = parsed;

        return null;
    }

    private static ValidationProblem? _ParseScope(string? scope, string? tenant, out NotificationTenantFilter filter)
    {
        filter = NotificationTenantFilter.Any;

        if (string.IsNullOrEmpty(scope))
        {
            return string.IsNullOrEmpty(tenant) ? null : _TenantNotAcceptedProblem();
        }

        if (string.Equals(scope, "host", StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(tenant))
            {
                return _TenantNotAcceptedProblem();
            }

            filter = NotificationTenantFilter.Host;

            return null;
        }

        if (string.Equals(scope, "tenant", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(tenant))
            {
                return DashboardValidation.Problem(
                    "tenant",
                    DashboardValidation.RequiredRule,
                    "tenant is required when scope is tenant."
                );
            }

            if (_ValidateKey("tenant", tenant, NotificationFieldLimits.TenantIdMaxLength) is { } tenantProblem)
            {
                return tenantProblem;
            }

            filter = NotificationTenantFilter.Of(tenant);

            return null;
        }

        return DashboardValidation.Problem("scope", DashboardValidation.EnumRule, "scope must be host or tenant.");
    }

    private static ValidationProblem _TenantNotAcceptedProblem() =>
        DashboardValidation.Problem(
            "tenant",
            DashboardValidation.InvalidRule,
            "tenant is accepted only when scope is tenant."
        );

    private static ValidationProblem? _ValidateOptionalKey(string field, string? value, int maxLength) =>
        string.IsNullOrEmpty(value) ? null : _ValidateKey(field, value, maxLength);

    private static ValidationProblem? _ValidateKey(string field, string value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return DashboardValidation.Problem(
                field,
                DashboardValidation.InvalidRule,
                $"{field} must not be white space."
            );
        }

        if (value.Length > maxLength)
        {
            return DashboardValidation.Problem(
                field,
                DashboardValidation.MaxLengthRule,
                string.Create(CultureInfo.InvariantCulture, $"{field} must be at most {maxLength} characters.")
            );
        }

        try
        {
            Argument.IsPortableKey(value, paramName: field);

            return null;
        }
        catch (ArgumentException exception)
        {
            return DashboardValidation.Problem(field, DashboardValidation.InvalidRule, exception.Message);
        }
    }

    private static bool _TryParseLimit(string? value, out int limit)
    {
        limit = _DefaultLimit;

        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            return false;
        }

        limit = Math.Clamp(parsed, 1, _MaxLimit);

        return true;
    }

    private static bool _IsStoreFailure(Exception exception, CancellationToken cancellationToken) =>
        exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested;

    private ProblemHttpResult _StoreFailed(Exception exception, string read)
    {
        _logger.LogNotificationsReadFailed(exception, read);

        // The dashboard maps no problem details of its own, so a failing store would surface as a 500 with nothing
        // the view can say; the fixed message keeps keys and SQL out of the response.
        return TypedResults.Problem(detail: Unavailable, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}

internal static partial class NotificationsEndpointsLogs
{
    [LoggerMessage(
        EventId = 2500,
        EventName = "NotificationsDashboardReadFailed",
        Level = LogLevel.Warning,
        Message = "Notifications dashboard could not read the {Read}; the view shows the store as unavailable."
    )]
    internal static partial void LogNotificationsReadFailed(this ILogger logger, Exception exception, string read);
}
