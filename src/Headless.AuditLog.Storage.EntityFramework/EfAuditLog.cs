// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.Internal;
using Headless.Checks;
using Headless.Context;
using Headless.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

internal sealed class EfAuditLog<TContext>(
    TContext context,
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
    /// <inheritdoc />
    public Task LogAsync(AuditLogWriteRequest request, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (!options.Value.IsEnabled)
        {
            return Task.CompletedTask;
        }

        var entry = context
            .Set<AuditLogEntry>()
            .Add(
                ExplicitAuditLogEntry.Create(
                    request,
                    currentUser,
                    currentTenant,
                    correlationIdProvider,
                    request.CreatedAt ?? timeProvider.GetUtcNow(),
                    options.Value,
                    clientInfo
                )
            );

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
}
