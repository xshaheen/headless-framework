// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.Internal;
using Headless.Checks;
using Headless.Context;
using Headless.MultiTenancy;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

internal sealed class EfAuditLog<TContext>(
    TContext context,
    IDbContextFactory<TContext> dbFactory,
    ICurrentUser currentUser,
    ICurrentTenant currentTenant,
    ICorrelationIdProvider correlationIdProvider,
    TimeProvider timeProvider,
    IOptions<AuditLogOptions> options,
    IEnumerable<IAuditLogEntryEnricher> enrichers,
    EfAuditLogCommittedRows committedRows,
    IAuditClientInfoProvider? clientInfo = null
) : IAuditLog<TContext>
    where TContext : DbContext
{
    private const string _Owner = "the EF Core audit log storage";

    /// <inheritdoc />
    public Task LogAsync(AuditLogWriteRequest request, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!options.Value.IsEnabled)
        {
            return Task.CompletedTask;
        }

        var entry = context.Set<AuditLogEntry>().Add(_CreateEntry(request));

        try
        {
            enrichers.Enrich(entry, request.Properties);
        }
        catch
        {
            // The caller may catch this and still save: the row must not go out with its columns half filled.
            entry.State = EntityState.Detached;

            throw;
        }

        committedRows.Track(context, entry.Entity);

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task LogAsync(
        IUnitOfWork unitOfWork,
        AuditLogWriteRequest request,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(unitOfWork);
        Argument.IsNotNull(request);

        if (!options.Value.IsEnabled)
        {
            return Task.CompletedTask;
        }

        // Not the scoped context: it cannot adopt a unit it did not begin when that unit runs on raw ADO.NET, and saving
        // it here would also flush the caller's own pending changes.
        return EntityFrameworkEnlistment.RunAsync(
            dbFactory,
            unitOfWork,
            _Owner,
            AuditLogUnitWrites.Operation,
            async (enlisted, ct) =>
            {
                var entry = enlisted.Set<AuditLogEntry>().Add(_CreateEntry(request));
                enrichers.Enrich(entry, request.Properties);
                AuditLogUnitWrites.PreventReplayWhenObserved(unitOfWork);

                // The context is disposed right after, so skip AcceptAllChanges and its JSON column snapshotting.
                var written = await enlisted
                    .SaveChangesAsync(acceptAllChangesOnSuccess: false, ct)
                    .ConfigureAwait(false);
                committedRows.CountWithUnit(unitOfWork, enlisted, count: 1);

                return written;
            },
            cancellationToken
        );
    }

    private AuditLogEntry _CreateEntry(AuditLogWriteRequest request) =>
        ExplicitAuditLogEntry.Create(
            request,
            currentUser,
            currentTenant,
            correlationIdProvider,
            request.CreatedAt ?? timeProvider.GetUtcNow(),
            options.Value,
            clientInfo
        );
}
