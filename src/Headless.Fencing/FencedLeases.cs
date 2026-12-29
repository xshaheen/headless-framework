// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;
using Headless.Hosting;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Headless.Fencing;

/// <summary>
/// Autonomous leases: each verb is one committed call on the provider's own connection, and the sweep runs each claim
/// and its handler in an owned unit the store begins.
/// </summary>
internal sealed partial class FencedLeases(
    LeaseRequestResolver resolver,
    ILeaseStore store,
    LeaseTakeoverAlerts alerts,
    IOptionsMonitor<FencingOptions>? options = null,
    TimeProvider? timeProvider = null,
    ILogger<FencedLeases>? logger = null
) : IFencedLeases
{
    private readonly ILogger _logger = logger ?? NullLogger<FencedLeases>.Instance;

    public ValueTask<LeaseGrantResult> GrantAsync(
        string kind,
        string resource,
        TimeSpan duration,
        CancellationToken cancellationToken = default
    )
    {
        return GrantAsync(kind, resource, duration, new LeaseGrantOptions(), cancellationToken);
    }

    public ValueTask<LeaseGrantResult> GrantAsync(
        string kind,
        string resource,
        TimeSpan duration,
        LeaseTakeover takeover,
        CancellationToken cancellationToken = default
    )
    {
        return GrantAsync(kind, resource, duration, new LeaseGrantOptions { Takeover = takeover }, cancellationToken);
    }

    public async ValueTask<LeaseGrantResult> GrantAsync(
        string kind,
        string resource,
        TimeSpan duration,
        LeaseGrantOptions options,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.Resolve(kind, resource);
        duration = resolver.ValidateDuration(duration);
        LeaseRequestResolver.ValidateGrantOptions(options);

        var result = await store.GrantAsync(key, duration, options, cancellationToken).ConfigureAwait(false);
        alerts.OnGranted(result);

        return result;
    }

    public async ValueTask<LeaseSnapshot?> GetCurrentAsync(
        string kind,
        string resource,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.Resolve(kind, resource);

        return await store.GetCurrentAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LeaseSnapshot?> GetCurrentAsync(
        string kind,
        string resource,
        DbConnection connection,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.Resolve(kind, resource);
        Argument.IsNotNull(connection);

        return await store.GetCurrentAsync(key, connection, transaction, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<FencedLease?> RevokeAsync(
        string kind,
        string resource,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.Resolve(kind, resource);

        return await store.RevokeAsync(key, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LeaseFenceStatus> GetStatusAsync(
        FencedLease lease,
        CancellationToken cancellationToken = default
    )
    {
        var key = LeaseRequestResolver.ResolveLease(lease);

        return await store.GetStatusAsync(key, lease.Generation, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LeaseFenceStatus> GetStatusAsync(
        FencedLease lease,
        DbConnection connection,
        DbTransaction? transaction = null,
        CancellationToken cancellationToken = default
    )
    {
        var key = LeaseRequestResolver.ResolveLease(lease);
        Argument.IsNotNull(connection);

        return await store
            .GetStatusAsync(key, lease.Generation, connection, transaction, cancellationToken)
            .ConfigureAwait(false);
    }

    public ValueTask<LeaseRenewalResult> RenewAsync(
        FencedLease lease,
        TimeSpan duration,
        CancellationToken cancellationToken = default
    )
    {
        return _RenewAsync(lease, duration, progress: null, cancellationToken);
    }

    public ValueTask<LeaseRenewalResult> RenewAsync(
        FencedLease lease,
        TimeSpan duration,
        LeaseProgress progress,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(progress);

        return _RenewAsync(lease, duration, progress, cancellationToken);
    }

    private async ValueTask<LeaseRenewalResult> _RenewAsync(
        FencedLease lease,
        TimeSpan duration,
        LeaseProgress? progress,
        CancellationToken cancellationToken
    )
    {
        var key = LeaseRequestResolver.ResolveLease(lease);
        duration = resolver.ValidateDuration(duration);
        LeaseRequestResolver.ValidateProgress(progress);

        return await store
            .RenewAsync(key, lease.Generation, duration, progress, cancellationToken)
            .ConfigureAwait(false);
    }

    public async ValueTask<LeaseSettlementStatus> SettleAsync(
        FencedLease lease,
        CancellationToken cancellationToken = default
    )
    {
        var key = LeaseRequestResolver.ResolveLease(lease);

        return await store.SettleAsync(key, lease.Generation, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LeaseSettlementStatus> ReleaseAsync(
        FencedLease lease,
        CancellationToken cancellationToken = default
    )
    {
        var key = LeaseRequestResolver.ResolveLease(lease);

        return await store.ReleaseAsync(key, lease.Generation, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<LeaseSweepResult> SweepExpiredAsync(
        string kind,
        Func<ExpiredLease, IUnitOfWork, CancellationToken, ValueTask> handler,
        int limit,
        CancellationToken cancellationToken = default
    )
    {
        var storedKind = LeaseRequestResolver.ResolveKind(kind);
        Argument.IsNotNull(handler);
        Argument.IsPositive(limit);

        var handled = new List<ExpiredLease>();
        var failures = new List<LeaseSweepFailure>();

        // The cursor moves past every visited lease, committed or not, so a lease whose handler threw is left for a
        // later call instead of being re-claimed in a loop by this one.
        ExpiredLease? cursor = null;

        while (handled.Count + failures.Count < limit)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var claimed = await _SweepOneAsync(storedKind, cursor, handler, cancellationToken).ConfigureAwait(false);

            if (claimed is null)
            {
                break;
            }

            cursor = claimed.Value.Lease;

            if (claimed.Value.Failure is null)
            {
                handled.Add(claimed.Value.Lease);
            }
            else
            {
                failures.Add(claimed.Value.Failure);
            }
        }

        return new LeaseSweepResult(handled, failures);
    }

    public async ValueTask<int> PurgeAsync(
        string kind,
        TimeSpan olderThan,
        CancellationToken cancellationToken = default
    )
    {
        var storedKind = LeaseRequestResolver.ResolveKind(kind);
        Argument.IsPositiveOrZero(olderThan);

        var retention = (options?.CurrentValue.Retention ?? new FencingRetentionOptions()).ToBatchOptions();
        var result = await RetentionDrainRunner
            .RunAsync(
                retention,
                (batchSize, ct) => store.PurgeBatchAsync(storedKind, olderThan, batchSize, ct),
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        return result.DeletedCount;
    }

    private async ValueTask<(ExpiredLease Lease, LeaseSweepFailure? Failure)?> _SweepOneAsync(
        string kind,
        ExpiredLease? cursor,
        Func<ExpiredLease, IUnitOfWork, CancellationToken, ValueTask> handler,
        CancellationToken cancellationToken
    )
    {
        var unit = await store.BeginOwnedUnitAsync(cancellationToken).ConfigureAwait(false);

        await using (unit.ConfigureAwait(false))
        {
            // The store began the unit itself, so it needs no enlistment check before the claim runs in it.
            var lease = await store
                .ClaimExpiredEnlistedAsync(unit, kind, cursor, cancellationToken)
                .ConfigureAwait(false);

            if (lease is null)
            {
                await unit.RollbackAsync().ConfigureAwait(false);

                return null;
            }

            try
            {
                await handler(lease, unit, cancellationToken).ConfigureAwait(false);

                // The claim and the handoff are the lease's final writes; once the handler has run, a late cancel
                // must not discard them. A fault from an OnCompleted callback after the transaction committed still
                // leaves the abandonment durable, so log it and treat the lease as handled.
                try
                {
                    await unit.CompleteAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (unit.State == UnitOfWorkState.Completed)
                {
                    LogSweepPostCommitDrainFaulted(
                        _logger,
                        lease.Kind,
                        lease.Resource,
                        lease.TenantId,
                        lease.Generation,
                        ex
                    );
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await unit.RollbackAsync().ConfigureAwait(false);

                throw;
            }
            catch (Exception e)
            {
                await unit.RollbackAsync().ConfigureAwait(false);

                return (lease, new LeaseSweepFailure(lease, e));
            }

            // Reported only once the abandonment committed: a claim the handler rolled back never counted.
            alerts.OnAbandoned(lease);

            return (lease, null);
        }
    }

    [LoggerMessage(
        EventId = 3,
        EventName = "FencedLeaseSweepPostCommitDrainFaulted",
        Level = LogLevel.Warning,
        Message = "Fenced lease {Kind}/{Resource} (tenant {TenantId}, generation {Generation}) was abandoned and "
            + "committed, but a post-commit completion callback faulted."
    )]
    // ReSharper disable once InconsistentNaming
    private static partial void LogSweepPostCommitDrainFaulted(
        ILogger logger,
        string kind,
        string resource,
        string? tenantId,
        long generation,
        Exception exception
    );
}
