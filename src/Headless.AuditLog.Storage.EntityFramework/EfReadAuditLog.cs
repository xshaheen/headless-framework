// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Internal;
using Headless.Primitives;
using Headless.UnitOfWork.Internal;
using Microsoft.EntityFrameworkCore;

namespace Headless.AuditLog;

internal sealed class EfReadAuditLog<TContext>(IDbContextFactory<TContext> dbFactory) : IReadAuditLog<TContext>
    where TContext : DbContext
{
    /// <inheritdoc />
    public async Task<ContinuationPage<AuditLogEntryData>> QueryAsync(
        AuditLogQuery query,
        CancellationToken cancellationToken = default
    )
    {
        var position = AuditLogPaging.Validate(query);

        // The caller's TransactionScope must not hold the entries this reads until it ends.
        return await AmbientTransaction
            .RunSuppressedAsync((self: this, query, position, cancellationToken), static state =>
                state.self._QueryCoreAsync(state.query, state.position, state.cancellationToken)
            )
            .ConfigureAwait(false);
    }

    private async Task<ContinuationPage<AuditLogEntryData>> _QueryCoreAsync(
        AuditLogQuery query,
        (DateTime CreatedAtUtc, long Id)? position,
        CancellationToken cancellationToken
    )
    {
        await using var context = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var entriesQuery = context.Set<AuditLogEntry>().AsNoTracking().AsQueryable();

        if (query.Action is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.Action == query.Action);
        }

        if (query.ActionPrefix is not null)
        {
            var pattern = SqlLikePattern.StartsWith(query.ActionPrefix);
            entriesQuery = entriesQuery.Where(e =>
                EF.Functions.Like(e.Action, pattern, SqlLikePattern.EscapeCharacter)
            );
        }

        if (query.EntityType is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.EntityType == query.EntityType);
        }

        if (query.EntityId is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.EntityId == query.EntityId);
        }

        if (query.UserId is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.UserId == query.UserId);
        }

        if (query.AccountId is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.AccountId == query.AccountId);
        }

        if (query.TenantId is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.TenantId == query.TenantId);
        }

        if (query.CorrelationId is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.CorrelationId == query.CorrelationId);
        }

        if (query.From is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.CreatedAt >= query.From.Value.UtcDateTime);
        }

        if (query.To is not null)
        {
            entriesQuery = entriesQuery.Where(e => e.CreatedAt < query.To.Value.UtcDateTime);
        }

        var newestFirst = query.Direction == AuditLogSortDirection.NewestFirst;

        if (position is { } after)
        {
            var (createdAt, id) = after;
            // State the CreatedAt bound on its own so PostgreSQL and SQL Server seek the (…, CreatedAt, Id)
            // indexes and prune CreatedAt partitions instead of scanning from the start on the OR predicate.
            entriesQuery = newestFirst
                ? entriesQuery.Where(e => e.CreatedAt <= createdAt && (e.CreatedAt < createdAt || e.Id < id))
                : entriesQuery.Where(e => e.CreatedAt >= createdAt && (e.CreatedAt > createdAt || e.Id > id));
        }

        var ordered = newestFirst
            ? entriesQuery.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id)
            : entriesQuery.OrderBy(e => e.CreatedAt).ThenBy(e => e.Id);

        // One extra row tells whether another page exists without a second count query.
        var entries = await RelationalAuditLogCancellation
            .ObserveAsync(
                context.RunStatementAsync(
                    ct => RelationalAuditLogCancellation.ObserveAsync(ordered.Take(query.Size + 1).ToListAsync(ct), ct),
                    cancellationToken
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        string? continuationToken = null;

        if (entries.Count > query.Size)
        {
            entries.RemoveAt(entries.Count - 1);
            var last = entries[^1];
            continuationToken = AuditLogPaging.Encode(last.CreatedAt, last.Id);
        }

        var items = entries.ConvertAll(e => new AuditLogEntryData
        {
            UserId = e.UserId,
            AccountId = e.AccountId,
            TenantId = e.TenantId,
            IpAddress = e.IpAddress,
            UserAgent = e.UserAgent,
            CorrelationId = e.CorrelationId,
            Action = e.Action,
            ChangeType = e.ChangeType,
            EntityType = e.EntityType,
            EntityId = e.EntityId,
            OldValues = e.OldValues,
            NewValues = e.NewValues,
            ChangedFields = e.ChangedFields,
            Success = e.Success,
            ErrorCode = e.ErrorCode,
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc)),
        });

        return new ContinuationPage<AuditLogEntryData>(items, query.Size, continuationToken);
    }
}
