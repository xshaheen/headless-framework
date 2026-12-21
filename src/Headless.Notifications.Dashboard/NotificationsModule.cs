// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Dashboard;
using Microsoft.Extensions.Logging;

namespace Headless.Notifications;

/// <summary>
/// The Notifications dashboard module: a read-only view of the notification send ledger across host and tenant scopes,
/// with per-status counts, filtered keyset paging, and single-send detail inspection. Every read goes through
/// <see cref="INotificationLedgerInspector"/>, and the module declares no command.
/// </summary>
/// <remarks>
/// Its sidebar count <c>sends</c> is the total number of stored sends across all statuses, capped at 10,000 per status.
/// Its one object kind is <c>notification-send</c>, identified by the send's GUID. Its API is mapped by
/// <see cref="NotificationsEndpoints"/>.
/// </remarks>
internal sealed class NotificationsModule(
    INotificationLedgerInspector inspector,
    ILogger<NotificationsEndpoints> logger
) : IDashboardModule, IDashboardCountSource, IDashboardObjectResolver
{
    /// <summary>The sidebar count key of the stored sends.</summary>
    public const string SendsCountKey = "sends";

    // The endpoints class validates the dependencies, so the module does not repeat the checks.
    private readonly NotificationsEndpoints _endpoints = new(inspector, logger);

    public string Id => NotificationsDashboardOptions.ModuleId;

    public string DisplayName => "Notifications";

    public DashboardModuleAssets Assets { get; } = NotificationsAssets.Create();

    public void MapEndpoints(DashboardModuleEndpoints endpoints)
    {
        Argument.IsNotNull(endpoints);

        _endpoints.Map(endpoints);
    }

    public async Task<IReadOnlyDictionary<string, DashboardCount>> GetCountsAsync(
        DashboardCountsRequest request,
        CancellationToken cancellationToken
    )
    {
        var counts = await inspector.CountAsync(new NotificationLedgerQuery(), cancellationToken).ConfigureAwait(false);

        return new Dictionary<string, DashboardCount>(StringComparer.Ordinal)
        {
            [SendsCountKey] = new() { Count = counts.Total.Count, Capped = counts.Total.Capped },
        };
    }

    /// <summary>Answers the one send an exact GUID names; any other text answers none.</summary>
    public async Task<IReadOnlyList<DashboardObject>> ResolveAsync(
        DashboardResolveRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        if (!Guid.TryParse(request.Query, out var id) || id == Guid.Empty)
        {
            return [];
        }

        var record = await inspector.GetByIdAsync(id, cancellationToken).ConfigureAwait(false);

        return record is null ? [] : [NotificationsObjects.From(record)];
    }
}
