// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog.Internal;
using Headless.Checks;
using Headless.Context;
using Headless.EntityFramework.Internal;
using Headless.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Headless.AuditLog;

// A context of its own keeps the write out of the caller's change tracker: saving the scoped context would also
// flush whatever entity changes the caller had pending.
internal sealed class EfAuditLogWriter<TContext>(
    IDbContextFactory<TContext> dbFactory,
    ICurrentUser currentUser,
    ICurrentTenant currentTenant,
    ICorrelationIdProvider correlationIdProvider,
    TimeProvider timeProvider,
    IOptions<AuditLogOptions> options,
    IEnumerable<IAuditLogEntryEnricher> enrichers,
    AuditLogMetrics metrics,
    IAuditClientInfoProvider? clientInfo = null
) : IAuditLogWriter<TContext>
    where TContext : DbContext
{
    /// <inheritdoc />
    public async Task WriteAsync(AuditLogWriteRequest request, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNull(request);

        if (!options.Value.IsEnabled)
        {
            return;
        }

        var createdAt = request.CreatedAt ?? timeProvider.GetUtcNow();

        await dbFactory
            .SaveStoreChangesAsync(
                (context, ct) =>
                {
                    // Built per attempt, because enrichers and save interceptors may already have changed the row a
                    // failed attempt staged.
                    var entry = ExplicitAuditLogEntry.Create(
                        request,
                        currentUser,
                        currentTenant,
                        correlationIdProvider,
                        createdAt,
                        options.Value,
                        clientInfo
                    );
                    enrichers.Enrich(context.Set<AuditLogEntry>().Add(entry), request.Properties);

                    // The context is disposed right after, so skip AcceptAllChanges and its JSON column snapshotting.
                    return context.SaveChangesAsync(acceptAllChangesOnSuccess: false, ct);
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        // The context is this writer's own, so its save commits before it returns.
        metrics.RowsCommitted(AuditLogMetrics.StorageEntityFramework, 1);
    }
}
