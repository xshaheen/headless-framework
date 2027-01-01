// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Fencing;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Headless.Messaging.Transport;
using Headless.MultiTenancy;
using Headless.Reliability;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Processor;

/// <summary>
/// Runs batches of an <see cref="IConsumeBatch{TMessage}"/> consumer: one attempt over many received rows, from the
/// permits and the leases to the outcome each row settles with, and the immediate retries that follow a failure.
/// </summary>
/// <remarks>
/// <para>
/// Each attempt leases and reserves its rows in one store call, drops the rows that cannot run (a body that does not
/// deserialize ends on its own, a row past its delivery deadline ends expired), builds a fresh consume context per row,
/// and runs the batch middleware and the handler once. Per-message consume middleware never runs, and no consume context
/// is ambient while the batch runs, because no single message caused it.
/// </para>
/// <para>
/// A handler that returns commits every row it did not fail, and its writes, even when it failed every row. A handler
/// that throws completes nothing: every row is charged the attempt, and the rows retry together while immediate retries
/// remain. With two or more rows a thrown exception never ends a row, because it says nothing about any one of them:
/// once the immediate retries are spent each row takes its own delayed retry, and the retry pickup runs it as a batch of
/// one, where the consumer's failure policy classifies the exception as usual.
/// </para>
/// <para>
/// The circuit hears one outcome per attempt: a success when the handler returned with at least one row consumed, and
/// one failure when it threw or failed every row.
/// </para>
/// </remarks>
internal sealed class BatchSubscribeExecutor(
    IServiceProvider provider,
    IDataStorage dataStorage,
    IMessageSerializer serializer,
    TimeProvider timeProvider,
    ILogger<BatchSubscribeExecutor> logger,
    IOptions<MessagingOptions> options,
    ICircuitBreakerStateManager? circuitBreakerStateManager = null,
    MessagingTelemetry? telemetry = null
) : IConsumeBatchExecutor, IAsyncDisposable
{
    private readonly MessagingOptions _options = options.Value;
    private readonly RetryPolicyOptions _retryPolicy = options.Value.RetryPolicy;
    private readonly string? _hostName = HostIdentity.GetInstanceHostname();
    private readonly MessagingTelemetry _telemetry = telemetry ?? MessagingTelemetry.Default;

    private readonly ConsumeOutcomes _outcomes = new(
        provider,
        timeProvider,
        options.Value,
        telemetry ?? MessagingTelemetry.Default,
        logger
    );

    // The lease-renewal timeout waits out a store that stopped answering, so it runs apart from the app clock.
    private readonly TimeProvider _backoffClock = BackoffClock.Resolve(provider);

    private readonly IMiddlewareDescriptorRegistry? _middlewareRegistry =
        provider.GetService<IMiddlewareDescriptorRegistry>();

    // Decided once per host, so an attempt that does not rehearse pays one check.
    private readonly bool _rehearses = InboxRehearsal.IsOn(provider);

    private readonly IMessageClaimCheck? _claimCheck = provider.GetService<IMessageClaimCheck>();

    private readonly IConsumeContextAccessor? _consumeContextAccessor = provider.GetService<IConsumeContextAccessor>();

    private readonly IConsumeBatchMiddlewarePipeline _pipeline = provider.GetService<IConsumeBatchMiddlewarePipeline>()
        ?? new ConsumeBatchMiddlewarePipeline(provider);

    private readonly Lazy<MessagingTransports?> _transports = new(provider.GetService<MessagingTransports>);

#pragma warning disable CA2213 // False positive: the container owns the host's limiters and disposes them, not this executor.
    private readonly ConsumerRateLimiters? _rateLimiters = provider.GetService<ConsumerRateLimiters>();
#pragma warning restore CA2213

    // Rows waiting for their permits hold no lease once the batcher let them go, so their dispatch grace would run out
    // and the retry pickup would take them; they are kept out of pickup until the permits arrive.
    private readonly WaitingRows _permitWaits = new(
        dataStorage.DeferReceivedDispatchAsync,
        dataStorage.RenewReceiveLeaseAsync,
        options.Value.RetryPolicy,
        timeProvider,
        BackoffClock.Resolve(provider),
        logger,
        dataStorage.DeferReceivedDispatchesAsync,
        dataStorage.RenewReceiveLeasesAsync
    );

    public ValueTask DisposeAsync() => new(_permitWaits.StopAsync());

    public async ValueTask ExecuteAsync(ClosedConsumeBatch batch, CancellationToken cancellationToken)
    {
        // Surfaces to OnTerminal as TerminalMessageInfo.ServiceProvider; the handler runs in a scope of each attempt's own.
        await using var dispatchScope = provider.CreateAsyncScope();
        await _RunAsync(
                batch.Descriptor,
                [.. batch.Messages],
                batch.TenantId,
                batch.Completion,
                dispatchScope.ServiceProvider,
                executionState: null,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    public async ValueTask ExecuteRetryAsync(
        MediumMessage message,
        ConsumerExecutorDescriptor descriptor,
        IServiceProvider dispatchServices,
        RetryExecutionState executionState,
        CancellationToken cancellationToken
    )
    {
        await _RunAsync(
                descriptor,
                [message],
                TenantContextScope.ResolveTenantId(message.Origin.Headers, logger),
                completion: null,
                dispatchServices,
                executionState,
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    private async Task _RunAsync(
        ConsumerExecutorDescriptor descriptor,
        List<MediumMessage> rows,
        string? tenantId,
        ConsumeBatchCompletion? completion,
        IServiceProvider dispatchServices,
        RetryExecutionState? executionState,
        CancellationToken cancellationToken
    )
    {
        var budget = new ConsumeRetryBudget(descriptor.FailurePolicy);
        var run = new BatchRun(
            descriptor,
            budget,
            tenantId,
            completion,
            dispatchServices,
            executionState,
            cancellationToken
        );
        var live = rows;
        try
        {
            foreach (var row in rows)
            {
                _PrepareRow(row);
            }

            live = await _EndRecoveredRowsAsync(run, rows).ConfigureAwait(false);
            while (live.Count > 0)
            {
                if (!await _AcquirePermitsAsync(run, live).ConfigureAwait(false))
                {
                    break;
                }

                live = await _ReserveAsync(run, live).ConfigureAwait(false);
                live = await _EndExpiredAsync(run, live).ConfigureAwait(false);
                var (members, retryNow) = await _DeserializeAsync(run, live).ConfigureAwait(false);
                live =
                    members.Count == 0
                        ? retryNow
                        :
                        [
                            .. await _AttemptWithDeferredRetriesAsync(run, members, retryNow).ConfigureAwait(false),
                            .. retryNow,
                        ];
                if (run.CancellationToken.IsCancellationRequested)
                {
                    if (live.Count > 0)
                    {
                        await _AbandonAsync(run, live, new OperationCanceledException(run.CancellationToken))
                            .ConfigureAwait(false);
                    }

                    break;
                }
            }
        }
#pragma warning disable CA1031 // Top of a batch dispatch: an unhandled fault abandons active leases and logs once.
        catch (Exception exception) when (!RetryHelper.IsCancellation(exception, run.CancellationToken))
#pragma warning restore CA1031
        {
            await _AbandonAsync(run, live, exception).ConfigureAwait(false);
        }
        finally
        {
            _ReleaseProbes(rows);
        }
    }

    private async Task<List<MediumMessage>> _AttemptWithDeferredRetriesAsync(
        BatchRun run,
        List<BatchMember> members,
        List<MediumMessage> retryNow
    )
    {
        if (retryNow.Count == 0)
        {
            return await _AttemptAsync(run, members).ConfigureAwait(false);
        }

        // Rows that failed claim-check resolution with an inline retry still hold active leases while the rest of the
        // batch runs; keeping them in _permitWaits renews those leases until the next pass reserves them (or abandons
        // them on shutdown) without coupling members' attempt cancellation to a deferred row's lease.
        var deferred = retryNow.ConvertAll(static row => new WaitingRow(row));
        foreach (var row in deferred)
        {
            _permitWaits.Add(row);
        }

        try
        {
            return await _AttemptAsync(run, members).ConfigureAwait(false);
        }
        finally
        {
            await _permitWaits.TakeAsync(deferred).ConfigureAwait(false);
        }
    }

    /// <summary>Prepares a row's envelope the way the single-message executor does before its first attempt.</summary>
    private void _PrepareRow(MediumMessage message)
    {
        // An operator works a replayed generation past the deadline its publisher set, or the replay could only fail.
        if (message.InboxKey is { Generation: > 0 } && message.Origin.Headers.Remove(Headers.DeliverBy))
        {
            message.HasUnpersistedOriginChanges = true;
        }

        // The receive path stored the envelope already naming this host; only a row another host received changes it.
        if (
            !message.Origin.Headers.TryGetValue(Headers.ExecutionInstanceId, out var storedInstanceId)
            || !string.Equals(storedInstanceId, _hostName, StringComparison.Ordinal)
        )
        {
            message.Origin.Headers[Headers.ExecutionInstanceId] = _hostName;
            message.HasUnpersistedOriginChanges = true;
        }
    }

    /// <summary>
    /// Ends, without running the handler, every row whose dispatch already reserved its final attempt before a crash, or
    /// whose retries are already past the consumer's budget; returns the rows that may run.
    /// </summary>
    private async Task<List<MediumMessage>> _EndRecoveredRowsAsync(BatchRun run, List<MediumMessage> rows)
    {
        List<MediumMessage>? live = null;
        List<FailureWrite>? writes = null;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var recovery = RetryHelper.DetectCrashRecoveredReservation(row.Retries, row.InlineAttempts, run.Budget)
                ?? RetryHelper.DetectBudgetOverrun(row.Retries, run.Budget);
            if (recovery is not { Result.Exception: { } reason })
            {
                live?.Add(row);
                continue;
            }

            live ??= rows.GetRange(0, i);

            // The recovery write is fenced on a lease like every row write; a row handed over without one takes a plain
            // lease, because the crashed reservation is already spent.
            if (
                row.Lease.State is not RowLeaseState.Active
                && !await dataStorage
                    .LeaseReceiveAsync(row, _retryPolicy.DispatchTimeout, run.CancellationToken)
                    .ConfigureAwait(false)
            )
            {
                continue;
            }

            var decision = DeliverByEnvelope.IsExpired(row.Origin.Headers, timeProvider.GetUtcNow())
                ? MessagingRetryDecision.SilentExpiry
                : run.Budget.Decide(row.Retries, ConsumeOutcomes.InlineRetriesCompleted(row), exception: null);
            (writes ??= []).Add(
                _outcomes.PrepareFailure(row, reason, run.Budget, decision, budgetSpent: !decision.IsSilentExpiry)
            );
        }

        if (writes is not null)
        {
            await _WriteFailuresAsync(run, writes).ConfigureAwait(false);
        }

        return live ?? rows;
    }

    /// <summary>
    /// Takes one rate-limit permit per row that will run, holding no lease while it waits, so a throttled batch holds
    /// neither a connection nor lease time. A persisted retry defers unleased instead of waiting when no permit is
    /// free, returning <see langword="false"/> to end the dispatch.
    /// </summary>
    private async Task<bool> _AcquirePermitsAsync(BatchRun run, List<MediumMessage> rows)
    {
        var descriptor = run.Descriptor;
        if (_rateLimiters is null || descriptor.RateLimit is not { } rateLimit)
        {
            return true;
        }

        var now = timeProvider.GetUtcNow();
        var permits = 0;
        foreach (var row in rows)
        {
            // A row past its deadline will not run, so it leaves its permit to live work.
            if (!DeliverByEnvelope.IsExpired(row.Origin.Headers, now))
            {
                permits++;
            }
        }

        if (permits == 0)
        {
            return true;
        }

        // A persisted retry holds its row's claim and its consumer's turn (always a batch of one), so it takes a permit
        // now or puts the row back for later; its immediate retries land here too and do the same.
        if (
            run.ExecutionState is { DefersWhenThrottled: true } executionState
            && dataStorage is ICircuitRetryDeferralStorage deferralStorage
            && rows is [{ Lease.State: RowLeaseState.Active } retryRow]
        )
        {
            if (!_rateLimiters.TryAcquire(descriptor))
            {
                await _outcomes
                    .DeferForRateLimitAsync(retryRow, rateLimit, deferralStorage, executionState)
                    .ConfigureAwait(false);
                return false;
            }

            return true;
        }

        var storageIds = rows.ConvertAll(static row => row.StorageId);
        var wait = _rateLimiters.WaitAsync(descriptor, storageIds, permits, run.CancellationToken);
        if (wait.IsCompleted)
        {
            await wait.ConfigureAwait(false);
            return true;
        }

        var waiting = rows.ConvertAll(static row => new WaitingRow(row));
        foreach (var row in waiting)
        {
            _permitWaits.Add(row);
        }

        try
        {
            await wait.ConfigureAwait(false);
        }
        finally
        {
            await _permitWaits.TakeAsync(waiting).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Leases and reserves the next attempt of every row: rows handed over unleased in one store call, rows already
    /// leased (a retry pickup's claim, or an immediate retry's kept lease) in one bulk reservation call. Returns the
    /// rows reserved.
    /// </summary>
    private async Task<List<MediumMessage>> _ReserveAsync(BatchRun run, List<MediumMessage> rows)
    {
        var reserved = new List<MediumMessage>(rows.Count);
        var unleased = new List<MediumMessage>();
        var leased = new List<MediumMessage>();
        foreach (var row in rows)
        {
            if (row.Lease.State is not RowLeaseState.Active)
            {
                unleased.Add(row);
            }
            else
            {
                leased.Add(row);
            }
        }

        if (unleased.Count > 0)
        {
            var results = await dataStorage
                .LeaseReceivesAndReserveAttemptsAsync(unleased, _retryPolicy.DispatchTimeout, run.CancellationToken)
                .ConfigureAwait(false);
            for (var i = 0; i < unleased.Count; i++)
            {
                if (results[i].IsApplied)
                {
                    reserved.Add(unleased[i]);
                }
            }
        }

        if (leased.Count > 0)
        {
            var results = await dataStorage
                .ReserveReceiveAttemptsAsync(leased, run.CancellationToken)
                .ConfigureAwait(false);
            for (var i = 0; i < leased.Count; i++)
            {
                if (results[i].IsApplied)
                {
                    reserved.Add(leased[i]);
                }
            }
        }

        foreach (var row in reserved)
        {
            _outcomes.RecordInboxMetric(row, InboxMetricKind.Attempt, InboxMetricOutcome.Reserved);
        }

        // Rows keep their arrival order, so the handler sees the batch in the order its messages came.
        if (reserved.Count == rows.Count)
        {
            return rows;
        }

        var kept = new HashSet<MediumMessage>(reserved, ReferenceEqualityComparer.Instance);
        return rows.FindAll(kept.Contains);
    }

    /// <summary>
    /// Ends every row past its delivery deadline, in one write and outside any transaction, before the handler runs:
    /// nobody can deliver such a message anymore, so it neither runs nor counts as a consumer failure.
    /// </summary>
    private async Task<List<MediumMessage>> _EndExpiredAsync(BatchRun run, List<MediumMessage> rows)
    {
        var now = timeProvider.GetUtcNow();
        var expired = rows.FindAll(row => DeliverByEnvelope.IsExpired(row.Origin.Headers, now));
        if (expired.Count == 0)
        {
            return rows;
        }

        var writes = expired.ConvertAll(row =>
        {
            logger.MessageDeliverByExceededBeforeAttempt(row.StorageId);
            return _outcomes.PrepareFailure(
                row,
                new MessageDeliverByExceededException(DeliverByEnvelope.GetDeadline(row.Origin.Headers)),
                run.Budget,
                MessagingRetryDecision.SilentExpiry,
                budgetSpent: false
            );
        });
        await _WriteFailuresAsync(run, writes).ConfigureAwait(false);

        var ended = new HashSet<MediumMessage>(expired, ReferenceEqualityComparer.Instance);
        return rows.FindAll(row => !ended.Contains(row));
    }

    /// <summary>
    /// Reads each row's body as the consumer's message type, reading a claimed body back through the claim check first.
    /// A row whose body can never be read (a payload defect, or a claimed body that is missing or does not match its
    /// header) ends exhausted on its own. A row whose claimed body cannot be read now (a store error, or no claim check on
    /// this host) is settled through the failure policy on its own. Either way the rest of the batch runs without it.
    /// </summary>
    /// <returns>The rows to run, and the failed rows whose policy retries them at once as the next attempt.</returns>
    private async Task<(List<BatchMember> Members, List<MediumMessage> RetryNow)> _DeserializeAsync(
        BatchRun run,
        List<MediumMessage> rows
    )
    {
        var messageType = run.Descriptor.MessageType
            ?? throw new InvalidOperationException(
                $"Batch consumer {run.Descriptor.ConsumerType.Name} of message '{run.Descriptor.MessageName}' declares "
                    + "no message type."
            );

        var members = new List<BatchMember>(rows.Count);
        List<FailureWrite>? failed = null;
        foreach (var row in rows)
        {
            try
            {
                var instance = await SubscribeInvoker
                    .ResolveMessageAsync(
                        serializer,
                        _options.JsonSerializerOptions,
                        _claimCheck,
                        row.Origin,
                        messageType,
                        run.CancellationToken
                    )
                    .ConfigureAwait(false);
                members.Add(new BatchMember(row, instance));
            }
            catch (Exception exception)
                when (exception is MessageDeserializationException or MessageClaimCheckException)
            {
                logger.ConsumerExecuteFailed(
                    exception,
                    LogSanitizer.Sanitize(row.Origin.Name),
                    row.StorageId,
                    row.Origin.GetExecutionInstanceId()
                );
                (failed ??= []).Add(
                    _outcomes.PrepareFailure(
                        row,
                        exception,
                        run.Budget,
                        MessagingRetryDecision.Exhausted,
                        budgetSpent: false
                    )
                );
            }
            catch (Exception exception) when (RetryHelper.IsCancellation(exception, run.CancellationToken))
            {
                // A shutdown is not the rows' failure: restore any planned counters from earlier rows in this loop,
                // release every lease, read or not, and charge nothing, as an attempt cancelled mid-run does.
                if (failed is not null)
                {
                    foreach (var write in failed)
                    {
                        write.Message.Retries = write.OriginalRetries;
                        write.Message.InlineAttempts = write.OriginalInlineAttempts;
                    }
                }

                logger.StoredMessageExecutionCanceled(row.StorageId);
                await _AbandonAsync(run, rows, exception).ConfigureAwait(false);
                return ([], []);
            }
            catch (Exception exception)
            {
                // Only claimed rows do I/O here, so this is a claimed body that cannot be read now. Leaving it uncaught
                // would end the whole dispatch with every row still leased and no failure written.
                logger.ConsumerExecuteFailed(
                    exception,
                    LogSanitizer.Sanitize(row.Origin.Name),
                    row.StorageId,
                    row.Origin.GetExecutionInstanceId()
                );
                var retryable = _outcomes.IsRetryable(
                    exception,
                    run.Budget.Policy,
                    row.StorageId,
                    run.CancellationToken
                );
                var decision = retryable
                    ? run.Budget.Decide(row.Retries, ConsumeOutcomes.InlineRetriesCompleted(row), exception)
                    : MessagingRetryDecision.Exhausted;
                (failed ??= []).Add(
                    _outcomes.PrepareFailure(row, exception, run.Budget, decision, budgetSpent: retryable)
                );
            }
        }

        if (failed is null)
        {
            return (members, []);
        }

        var results = await _WriteFailuresAsync(run, failed).ConfigureAwait(false);

        var retryNow = new List<MediumMessage>();
        for (var i = 0; i < failed.Count; i++)
        {
            if (results[i].IsApplied && failed[i].State.IsInlineRetryInFlight)
            {
                retryNow.Add(failed[i].Message);
            }
        }

        return (members, retryNow);
    }

    /// <summary>
    /// Runs one attempt over <paramref name="members"/> and settles every row. Returns the rows that retry at once, as
    /// the next attempt of this dispatch, still holding their leases.
    /// </summary>
    private async Task<List<MediumMessage>> _AttemptAsync(BatchRun run, List<BatchMember> members)
    {
        var descriptor = run.Descriptor;
        var rows = members.ConvertAll(static member => member.Row);
        var transactional =
            _options.MinimumInboxGuarantee is InboxGuarantee.Transactional
            && rows.TrueForAll(static row => row.InboxKey is not null);
        var startedAt = Stopwatch.GetTimestamp();
        var handlerReturned = false;
        MessageLeaseRenewal? renewal = null;

        // Read by the catches below: planning a failure moves its row's counters in memory before anything is written.
        BatchSettlement? planned = null;

        try
        {
            // The attempt's scope: a scoped service a failed attempt left dirty never carries into the retry, and on the
            // transactional tier the runner and the consumer share it, alive until commit or rollback.
            await using var attemptScope = run.DispatchServices.CreateAsyncScope();
            var attemptServices = attemptScope.ServiceProvider;

            // Opened in the frame that awaits the handler, so the tenant reaches the middleware, the handler, and the
            // runner's own writes; set inside an awaited helper, it would end before the handler ran.
            // A batch without a tenant opens a scope too, because the batcher's own context may carry one.
            using var tenantScope = _PropagatesTenant(descriptor)
                ? attemptServices.GetService<ICurrentTenant>()?.Change(run.TenantId)
                : null;

#pragma warning disable CA2000 // False positive: the finally below disposes it on every path; the catch filters read it, so it lives outside the try.
            renewal = MessageLeaseRenewal.StartMany(
                rows,
                dataStorage.RenewReceiveLeasesAsync,
                _retryPolicy,
                timeProvider,
                _backoffClock,
                logger,
                run.CancellationToken
            );
#pragma warning restore CA2000
            var leaseRenewal = renewal;

            try
            {
                BatchSettlement settlement;
                List<MediumMessage> retryNow;
                if (transactional)
                {
                    var succeededExpiresAt = timeProvider.GetUtcNow().Add(_options.SucceededMessageRetention);
                    foreach (var row in rows)
                    {
                        row.ExpiresAt = succeededExpiresAt;
                    }

                    BatchInvocation? rehearsal = null;
                    if (_rehearses && descriptor.Rehearse)
                    {
                        // Set while the rehearsal flushes, so a store fault there hands the rows back as without one.
                        rehearsal = await _RehearseAsync(run, members, leaseRenewal, () => handlerReturned = true)
                            .ConfigureAwait(false);
                        handlerReturned = false;
                    }

                    try
                    {
                        await attemptServices
                            .GetRequiredService<IInboxTransactionRunner>()
                            .ExecuteBatchAsync(
                                rows,
                                async (unitOfWork, token) =>
                                {
                                    BatchInvocation invocation;
                                    try
                                    {
                                        invocation = await _InvokeBatchAsync(
                                                run,
                                                members,
                                                unitOfWork,
                                                attemptServices,
                                                token
                                            )
                                            .ConfigureAwait(false);
                                    }
                                    finally
                                    {
                                        // Row writes fence on each lease, which an in-flight renewal could still move.
                                        await leaseRenewal.StopAsync().ConfigureAwait(false);
                                    }

                                    // Rolls the unit back: another node may own a row now.
                                    leaseRenewal.ThrowIfLost();
                                    handlerReturned = true;
                                    planned = _Plan(run, invocation);

                                    return new InboxBatchSettlement(
                                        planned.Completed,
                                        planned.Failed.ConvertAll(static write => write.ToChange())
                                    );
                                },
                                leaseRenewal.AttemptToken
                            )
                            .ConfigureAwait(false);
                    }
                    catch (Exception exception)
                        when (rehearsal is not null
                            && InboxRehearsal.IsBrokenRepeat(exception, leaseRenewal.AttemptToken)
                        )
                    {
                        logger.ConsumerFailedAfterRehearsal(exception, descriptor.ResolvedConsumerIdentity);
                        throw;
                    }

                    settlement = planned!;
                    _LogRowsFailedAfterRehearsal(descriptor, rehearsal, settlement, leaseRenewal.AttemptToken);
                    _AfterCompleted(run, settlement.Completed);
                    await _AfterFailuresWrittenAsync(
                            run,
                            settlement.Failed,
                            [.. settlement.Failed.Select(static _ => true)]
                        )
                        .ConfigureAwait(false);
                    retryNow =
                    [
                        .. settlement
                            .Failed.Where(static write => write.State.IsInlineRetryInFlight)
                            .Select(static write => write.Message),
                    ];
                }
                else
                {
                    var invocation = await _InvokeBatchAsync(
                            run,
                            members,
                            unitOfWork: null,
                            attemptServices,
                            renewal.AttemptToken
                        )
                        .ConfigureAwait(false);

                    // The row writes are fenced on each lease, which a renewal in flight could still move.
                    await renewal.StopAsync().ConfigureAwait(false);
                    renewal.ThrowIfLost();
                    handlerReturned = true;
                    planned = _Plan(run, invocation);
                    settlement = planned;

                    if (
                        await _SettleDurableAsync(run, rows, settlement).ConfigureAwait(false)
                        is not { } durableRetryNow
                    )
                    {
                        return [];
                    }

                    retryNow = durableRetryNow;
                }

                await _ReportOutcomeAsync(run, rows, settlement).ConfigureAwait(false);
                if (logger.IsEnabled(LogLevel.Information))
                {
                    logger.ConsumeBatchExecuted(
                        descriptor.ResolvedConsumerIdentity,
                        rows.Count,
                        settlement.Failed.Count,
                        Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds
                    );
                }

                return retryNow;
            }
            finally
            {
                // Every catch filter and state write below reads renewal.IsLost and fences on the lease identity,
                // which a renewal in flight could still move.
                await leaseRenewal.StopAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception) when (renewal is { IsLost: true })
        {
            // Another node may own a row now, so the attempt writes no outcome; the rows still held are let go at once
            // instead of waiting out the dispatch timeout.
            await _AbandonAsync(run, rows, exception).ConfigureAwait(false);
            return [];
        }
        catch (StaleInboxAttemptException exception)
        {
            // Nothing committed: the runner rolled back, and each surviving row holds the lease it held before the writes.
            await _AbandonAsync(run, rows, exception).ConfigureAwait(false);
            return [];
        }
        catch (IndeterminateInboxCommitException exception)
        {
            // Whether the rows committed is unknown, so nothing more is written; recovery settles them once the
            // leases end, as after a crash at this point.
            logger.ConsumeBatchAttemptAbandoned(exception, descriptor.ResolvedConsumerIdentity, rows.Count);
            return [];
        }
        catch (InboxAttemptNotStartedException exception)
            when (rows.TrueForAll(row => row.PreEntryFailures < _retryPolicy.MaxPreEntryFailures))
        {
            // The handler never ran, so the attempt goes back unspent; past the pre-entry bound it is charged instead.
            // No consumer failure either: the circuit neither counts it nor stays held by it.
            await _HandBackAsync(run, rows, exception.Fault).ConfigureAwait(false);
            return [];
        }
        catch (Exception exception)
            when (handlerReturned
                && _UnwrapCommitRollback(exception) is var fault
                && RelationalTransientFaults.IsTransient(fault, run.CancellationToken)
                && rows.TrueForAll(row => row.PreEntryFailures < _retryPolicy.MaxPreEntryFailures)
            )
        {
            // The handler finished and the store failed while flushing or committing its transactional rows, usually a
            // blip that clears: the attempt goes back unspent with back-off. It counts toward the pre-entry bound,
            // because the fault may come from the handler's own writes and recur on every pass; past the bound the
            // attempt is charged instead, so such a batch still reaches its retry budget. The outage counts once toward
            // the circuit, which is how a lasting outage pauses the consumer.
            _RestorePlannedCounters(planned);
            await _HandBackAsync(run, rows, fault).ConfigureAwait(false);
            await _ReportFailureAsync(rows[0], fault, run.CancellationToken).ConfigureAwait(false);
            return [];
        }
        catch (Exception exception) when (RetryHelper.IsCancellation(exception, run.CancellationToken))
        {
            // The host is stopping: the attempt is no failure, so its rows are let go for the next host to run.
            logger.StoredMessageExecutionCanceled(rows[0].StorageId);
            await _AbandonAsync(run, rows, exception).ConfigureAwait(false);
            return [];
        }
#pragma warning disable ERP022 // False positive: the failure is the attempt's outcome; it is logged and recorded on every row it charges.
        catch (Exception exception)
        {
            var thrown = exception switch
            {
                InboxAttemptNotStartedException notStarted => notStarted.Fault,
                UncommittedInboxCommitException uncommitted => uncommitted.InnerException ?? uncommitted,
                _ => exception,
            };
            _RestorePlannedCounters(planned);
            return await _FailWholeBatchAsync(run, rows, thrown).ConfigureAwait(false);
        }
#pragma warning restore ERP022
        finally
        {
            if (renewal is not null)
            {
                await renewal.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Runs the batch once in a scope of its own and rolls it back. A fault is the attempt's outcome, as if the batch had
    /// run only once. The caller's tenant is ambient, so this pass sees it too.
    /// </summary>
    /// <returns>
    /// The members as the rehearsal ran them, and the rows its handler failed; <see langword="null"/> when a body could
    /// not be read a second time, so the batch runs once.
    /// </returns>
    private async Task<BatchInvocation?> _RehearseAsync(
        BatchRun run,
        List<BatchMember> members,
        MessageLeaseRenewal leaseRenewal,
        Action onHandlerReturned
    )
    {
        // Each pass resolves its bodies, as each attempt does, so the committing pass sees what a retry would see.
        if (await _ReadAgainAsync(run, members).ConfigureAwait(false) is not { } rehearsed)
        {
            return null;
        }

        await using var scope = run.DispatchServices.CreateAsyncScope();
        var services = scope.ServiceProvider;
        BatchInvocation? invocation = null;

        await services
            .GetRequiredService<IInboxTransactionRunner>()
            .RehearseAsync(
                members[0].Row.StorageId,
                async (unitOfWork, token) =>
                {
                    invocation = await _InvokeBatchAsync(run, rehearsed, unitOfWork, services, token)
                        .ConfigureAwait(false);
                    onHandlerReturned();
                },
                leaseRenewal.AttemptToken
            )
            .ConfigureAwait(false);

        leaseRenewal.ThrowIfLost();

        return invocation;
    }

    private async Task<List<BatchMember>?> _ReadAgainAsync(BatchRun run, List<BatchMember> members)
    {
        var messageType = run.Descriptor.MessageType!;
        var again = new List<BatchMember>(members.Count);

        foreach (var member in members)
        {
            try
            {
                var instance = await SubscribeInvoker
                    .ResolveMessageAsync(
                        serializer,
                        _options.JsonSerializerOptions,
                        _claimCheck,
                        member.Row.Origin,
                        messageType,
                        run.CancellationToken
                    )
                    .ConfigureAwait(false);
                again.Add(member with { Instance = instance });
            }
            catch (Exception exception) when (!RetryHelper.IsCancellation(exception, run.CancellationToken))
            {
                logger.ConsumeBatchNotRehearsed(exception, run.Descriptor.ResolvedConsumerIdentity);
                return null;
            }
        }

        return again;
    }

    // A batch handler reports a message it cannot handle through Fail instead of throwing, so a row that was consumed in
    // the rehearsal and failed in the pass that commits is the same defect as a repeat that throws.
    private void _LogRowsFailedAfterRehearsal(
        ConsumerExecutorDescriptor descriptor,
        BatchInvocation? rehearsal,
        BatchSettlement settlement,
        CancellationToken attemptToken
    )
    {
        if (rehearsal is null || settlement.Failed.Count == 0)
        {
            return;
        }

        var failedBefore = new HashSet<MediumMessage>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < rehearsal.Members.Count; i++)
        {
            if (rehearsal.Batch.Failures.ContainsKey(rehearsal.Contexts[i]))
            {
                failedBefore.Add(rehearsal.Members[i].Row);
            }
        }

        var failedOnRepeat = settlement.Failed.Find(write =>
            !failedBefore.Contains(write.Message) && InboxRehearsal.IsBrokenRepeat(write.Exception, attemptToken)
        );
        if (failedOnRepeat is not null)
        {
            logger.ConsumerFailedAfterRehearsal(failedOnRepeat.Exception, descriptor.ResolvedConsumerIdentity);
        }
    }

    /// <summary>
    /// Builds a fresh consume context per row and the batch context over them, and runs the batch middleware and the
    /// handler once, inside the batch's span. This is the one call per attempt that runs consumer code.
    /// </summary>
    /// <remarks>
    /// No consume context becomes ambient, and no per-message consume middleware runs: neither belongs to any one
    /// message of a batch. The batch context is sealed once the handler returns or throws, so a late <c>Fail</c> cannot
    /// change an outcome already settled.
    /// </remarks>
    private async Task<BatchInvocation> _InvokeBatchAsync(
        BatchRun run,
        List<BatchMember> members,
        IUnitOfWork? unitOfWork,
        IServiceProvider services,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var descriptor = run.Descriptor;
        var binding = descriptor.MessageBinding
            ?? throw new InvalidOperationException(
                $"Batch consumer {descriptor.ConsumerType.FullName ?? descriptor.ConsumerType.Name} of message "
                    + $"'{descriptor.MessageName}' declares no message type."
            );

        var contexts = new ConsumeContext[members.Count];
        var rows = new MediumMessage[members.Count];
        for (var i = 0; i < contexts.Length; i++)
        {
            var row = members[i].Row;
            var context = binding.CreateContext(
                members[i].Instance,
                row,
                MessageHeader.View(row.Origin.Headers),
                TenantContextScope.ResolveTenantId(row.Origin.Headers, logger),
                descriptor.Lane,
                CultureContextScope.Resolve(row.Origin.Headers, logger)
            );
            context.CancellationToken = cancellationToken;
            context.UnitOfWork = unitOfWork;
            contexts[i] = context;
            rows[i] = row;
        }

        var batch = binding.CreateBatchContext(contexts, run.TenantId);
        batch.UnitOfWork = unitOfWork;

        // The batch runs from the inbox, away from the transport that delivered its messages, so its messaging.system
        // comes from the transport the consumer is bound to, as for a single message.
        var messagingSystem = _telemetry.IsEnabled
            ? _transports.Value?.FindSystemName(descriptor.TransportName, descriptor.Lane)
            : null;
        var activity = _telemetry.IsEnabled
            ? _telemetry.ConsumeBatchStart(descriptor, rows, run.TenantId, run.Completion, messagingSystem)
            : null;
        var startedAt = timeProvider.GetTimestamp();
        var previousTransactionalInboxUnit =
            unitOfWork is not null && _consumeContextAccessor is not null
                ? _consumeContextAccessor.HasActiveTransactionalInboxUnit
                : (bool?)null;

        if (previousTransactionalInboxUnit.HasValue)
        {
            _consumeContextAccessor!.HasActiveTransactionalInboxUnit = true;
        }

        try
        {
            var outcome = await _pipeline
                .ExecuteAsync(new ConsumeBatchExecution(descriptor, batch, rows, services), cancellationToken)
                .ConfigureAwait(false);

            if (outcome.TryGetError(out var error))
            {
                throw SubscriberExecutionFailedException.Returned(error);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Only the consume token decides the dispatch was cancelled; a handler's own timeout is a failure below. The
            // span ends un-errored, so a stopping host does not report its cut-off batches as failures.
            activity?.Dispose();
            throw;
        }
        catch (Exception exception)
        {
            _telemetry.ConsumeBatchError(
                activity,
                descriptor,
                messagingSystem,
                exception,
                _telemetry.Masker,
                _ElapsedMs(startedAt)
            );

            if (exception is SubscriberExecutionFailedException { ReturnedError: not null })
            {
                throw;
            }

            throw new SubscriberExecutionFailedException(LogSanitizer.Sanitize(exception.Message), exception);
        }
        finally
        {
            if (previousTransactionalInboxUnit.HasValue)
            {
                _consumeContextAccessor!.HasActiveTransactionalInboxUnit = previousTransactionalInboxUnit.Value;
            }

            // The pipeline seals the batch already; sealing here too keeps settlement safe from a pipeline that does not.
            batch.Seal();
        }

        _telemetry.ConsumeBatchStop(
            activity,
            descriptor,
            contexts,
            batch.Failures,
            messagingSystem,
            _telemetry.Masker,
            _ElapsedMs(startedAt)
        );

        return new BatchInvocation(batch, contexts, members);
    }

    private long _ElapsedMs(long startedAt) => (long)timeProvider.GetElapsedTime(startedAt).TotalMilliseconds;

    // The tenant scope follows the single-message path: it opens only where tenant propagation is configured for the
    // message, so a host without tenancy pays nothing for it.
    private bool _PropagatesTenant(ConsumerExecutorDescriptor descriptor) =>
        descriptor.MessageType is { } messageType
        && _middlewareRegistry is not null
        && _middlewareRegistry.TryGetConsumeDescriptors(messageType, descriptor.Lane, out var descriptors)
        && descriptors.Any(static m => m.MiddlewareType == typeof(TenantPropagationConsumeMiddleware));

    /// <summary>
    /// Splits a returned handler's rows into the ones it consumed and the ones it failed, and works out each failed
    /// row's next state as if a single-message consumer had thrown its exception.
    /// </summary>
    private BatchSettlement _Plan(BatchRun run, BatchInvocation invocation)
    {
        var failures = invocation.Batch.Failures;
        var completed = new List<MediumMessage>(invocation.Members.Count);
        var failed = new List<FailureWrite>();
        for (var i = 0; i < invocation.Members.Count; i++)
        {
            var row = invocation.Members[i].Row;
            if (!failures.TryGetValue(invocation.Contexts[i], out var failure))
            {
                completed.Add(row);
                continue;
            }

            // Wrapped as an error a single-message consumer returned, so both are classified by the same rule.
            var exception = failure.Error is { } error
                ? SubscriberExecutionFailedException.Returned(error)
                : failure.Exception;

            // A Fail during shutdown is no verdict on the row either; it keeps its retry.
            var retryable =
                RetryHelper.IsCancellation(exception, run.CancellationToken)
                || _outcomes.IsRetryable(exception, run.Budget.Policy, row.StorageId, run.CancellationToken);
            var decision = retryable
                ? run.Budget.Decide(row.Retries, ConsumeOutcomes.InlineRetriesCompleted(row), exception)
                : MessagingRetryDecision.Exhausted;
            failed.Add(_outcomes.PrepareFailure(row, exception, run.Budget, decision, budgetSpent: retryable));
        }

        return new BatchSettlement(completed, failed);
    }

    /// <summary>
    /// Settles a returned handler's rows below the transactional tier: the consumed rows in one success write, then the
    /// failed rows in one failure write. Returns the failed rows whose write applied and schedules an immediate retry,
    /// or <see langword="null"/> when a store fault ended settlement early after reporting the handler's outcome.
    /// </summary>
    private async Task<List<MediumMessage>?> _SettleDurableAsync(
        BatchRun run,
        List<MediumMessage> rows,
        BatchSettlement settlement
    )
    {
        if (settlement.Completed.Count > 0)
        {
            var expiresAt = timeProvider.GetUtcNow().Add(_options.SucceededMessageRetention);
            var changes = settlement.Completed.ConvertAll(row =>
            {
                row.ExpiresAt = expiresAt;
                return new ReceiveRetryStateChange
                {
                    Message = row,
                    State = StatusName.Succeeded,
                    // A plain success leaves the stored envelope alone; it is rewritten only when this attempt changed it.
                    ContentWrite = row.HasUnpersistedOriginChanges
                        ? MessageContentWrite.Refresh
                        : MessageContentWrite.Preserve,
                    OriginalRetries = row.Retries,
                    OriginalInlineAttempts = row.InlineAttempts,
                };
            });

            IReadOnlyList<ReceivedRowResult> results;
            try
            {
                // Not cancellable: the handler's work is done, and its outcome must land even while the host stops.
                results = await dataStorage
                    .ChangeReceiveRetryStatesAsync(changes, transaction: null, CancellationToken.None)
                    .ConfigureAwait(false);
            }
            catch (Exception exception) when (!RetryHelper.IsCancellation(exception, run.CancellationToken))
            {
                // The handler's work is done, so this is no consumer failure: retrying it inline, or counting it against
                // the circuit, would misreport it. The rows stay as they are, and the retry pickup settles them once
                // their leases end, which may run the handler again, as after a crash here (at least once).
                logger.ConsumeBatchSucceededButStateWriteFailed(
                    exception,
                    run.Descriptor.ResolvedConsumerIdentity,
                    settlement.Completed.Count
                );
                await _ReportSuccessAsync(settlement.Completed[0]).ConfigureAwait(false);
                return null;
            }

            var succeeded = new List<MediumMessage>(results.Count);
            for (var i = 0; i < results.Count; i++)
            {
                if (results[i].IsApplied)
                {
                    succeeded.Add(settlement.Completed[i]);
                }
                else
                {
                    _RecordLease(run, affected: false, keepLease: false);
                    logger.SkippingSuccessfulAlreadyTerminal(settlement.Completed[i].StorageId);
                }
            }

            _AfterCompleted(run, succeeded);
        }

        if (settlement.Failed.Count == 0)
        {
            return [];
        }

        // Not atomic with the success write: a crash between the two leaves the failed rows as spent reservations,
        // which crash recovery already bounds.
        IReadOnlyList<ReceivedRowResult> failureResults;
        try
        {
            failureResults = await _WriteFailuresAsync(run, settlement.Failed).ConfigureAwait(false);
        }
        catch (Exception exception) when (!RetryHelper.IsCancellation(exception, run.CancellationToken))
        {
            try
            {
                // The prepared writes stay fenced on the counters the attempt read: if the first write never landed,
                // this one lands with each row's own exception and decision; if it landed and lost its reply, the
                // store refuses this one so each row keeps its single charge.
                failureResults = await _WriteFailuresAsync(run, settlement.Failed).ConfigureAwait(false);
            }
            catch (Exception retryException) when (!RetryHelper.IsCancellation(retryException, run.CancellationToken))
            {
                // Both failure writes threw: release only the failed rows' leases (their spent attempt stays counted
                // via the stored reservation), leave completed rows untouched, and report the handler's real outcome.
                await _AbandonAsync(run, settlement.Failed.ConvertAll(static write => write.Message), retryException)
                    .ConfigureAwait(false);
                await _ReportOutcomeAsync(run, rows, settlement).ConfigureAwait(false);
                return null;
            }
        }

        var retryNow = new List<MediumMessage>(settlement.Failed.Count);
        for (var i = 0; i < settlement.Failed.Count; i++)
        {
            if (failureResults[i].IsApplied && settlement.Failed[i].State.IsInlineRetryInFlight)
            {
                retryNow.Add(settlement.Failed[i].Message);
            }
        }

        return retryNow;
    }

    /// <summary>Tells the observers and the inbox metrics about every row a success write consumed.</summary>
    private void _AfterCompleted(BatchRun run, List<MediumMessage> completed)
    {
        foreach (var row in completed)
        {
            _RecordLease(run, affected: true, keepLease: false);
            _outcomes.StateObservers.Notify(MessageType.Subscribe, row, StatusName.Succeeded, isTerminal: true);
            _outcomes.RecordInboxMetric(row, InboxMetricKind.Terminal, InboxMetricOutcome.Succeeded);
        }
    }

    /// <summary>
    /// Settles a thrown attempt: nothing completes, and every row is charged the attempt. With two or more rows the
    /// exception is no verdict on any one row, so it is always retried; a row runs alone before it can end on it.
    /// </summary>
    private async Task<List<MediumMessage>> _FailWholeBatchAsync(
        BatchRun run,
        List<MediumMessage> rows,
        Exception exception
    )
    {
        logger.ConsumeBatchFailed(exception, run.Descriptor.ResolvedConsumerIdentity, rows.Count);

        var retryable =
            rows.Count > 1
            || _outcomes.IsRetryable(exception, run.Budget.Policy, rows[0].StorageId, run.CancellationToken);
        var writes = rows.ConvertAll(row =>
        {
            var decision = retryable
                ? run.Budget.Decide(row.Retries, ConsumeOutcomes.InlineRetriesCompleted(row), exception)
                : MessagingRetryDecision.Exhausted;
            return _outcomes.PrepareFailure(row, exception, run.Budget, decision, budgetSpent: retryable);
        });

        // Written outside the rolled-back transaction, as a single-message failure is.
        var results = await _WriteFailuresAsync(run, writes).ConfigureAwait(false);
        var applied = results.Count(static result => result.IsApplied);
        if (applied > 0)
        {
            await _ReportFailureAsync(rows[0], exception, run.CancellationToken).ConfigureAwait(false);
        }

        var retryNow = new List<MediumMessage>(rows.Count);
        for (var i = 0; i < writes.Count; i++)
        {
            if (results[i].IsApplied && writes[i].State.IsInlineRetryInFlight)
            {
                retryNow.Add(writes[i].Message);
            }
        }

        return retryNow;
    }

    /// <summary>Reports the attempt's one circuit outcome.</summary>
    private async Task _ReportOutcomeAsync(BatchRun run, List<MediumMessage> rows, BatchSettlement settlement)
    {
        if (settlement.Completed.Count == 0 && settlement.Failed.Count > 0)
        {
            // The handler answered for every row and failed each one, which is a failure of the dependency it calls.
            await _ReportFailureAsync(rows[0], settlement.Failed[0].Exception, run.CancellationToken)
                .ConfigureAwait(false);
        }
        else
        {
            // A partial failure still shows the dependency answered.
            await _ReportSuccessAsync(rows[0]).ConfigureAwait(false);
        }
    }

    /// <summary>Writes the failure of many rows in one store call and runs what follows each write that landed.</summary>
    private async Task<IReadOnlyList<ReceivedRowResult>> _WriteFailuresAsync(BatchRun run, List<FailureWrite> writes)
    {
        if (writes.Count == 0)
        {
            return [];
        }

        // Not cancellable: once decided, the outcome must land even while the host stops, or the next pickup would run
        // the consumer as if the attempt had not been charged.
        var results = await dataStorage
            .ChangeReceiveRetryStatesAsync(
                writes.ConvertAll(static write => write.ToChange()),
                transaction: null,
                CancellationToken.None
            )
            .ConfigureAwait(false);
        await _AfterFailuresWrittenAsync(run, writes, [.. results.Select(static result => result.IsApplied)])
            .ConfigureAwait(false);

        return results;
    }

    private async Task _AfterFailuresWrittenAsync(BatchRun run, List<FailureWrite> writes, bool[] applied)
    {
        for (var i = 0; i < writes.Count; i++)
        {
            var write = writes[i];
            _RecordLease(run, applied[i], write.KeepLease);
            _outcomes.NotifyFailureWritten(write, applied[i]);
            if (applied[i] && write.IsTerminal)
            {
                await _outcomes
                    .FinishTerminalAsync(write, run.DispatchServices, run.CancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Gives back an attempt the store kept from running or settling, without charging it: each row's reserved attempt
    /// is returned and its retries stay, and the row is due again shortly. Each row counts the hand-back toward its
    /// pre-entry bound, so a fault that never clears still ends it.
    /// </summary>
    private async Task _HandBackAsync(BatchRun run, List<MediumMessage> rows, Exception fault)
    {
        logger.ConsumeBatchHandedBack(fault, run.Descriptor.ResolvedConsumerIdentity, rows.Count);

        var failedExpiresAt = timeProvider.GetUtcNow().Add(_options.FailedMessageRetention);
        var changes = rows.ConvertAll(row =>
        {
            var reservedInlineAttempts = row.InlineAttempts;
            row.PreEntryFailures++;
            row.InlineAttempts = Math.Max(0, reservedInlineAttempts - 1);
            row.RecordReceiveFailure(fault);
            row.ExceptionInfo = _telemetry.ExceptionInfoOf(fault);
            row.FailureFingerprint = MessagingFailureFingerprints.Of(fault);
            row.ExpiresAt = failedExpiresAt;

            return new ReceiveRetryStateChange
            {
                Message = row,
                State = StatusName.Scheduled,
                ContentWrite = MessageContentWrite.Refresh,
                RetryDelay = RetryDelay.Exactly(
                    ConsumeOutcomes.PreEntryBackoff.GetDelayedRetryDelay(Math.Max(1, row.PreEntryFailures))
                ),
                OriginalRetries = row.Retries,
                OriginalInlineAttempts = reservedInlineAttempts,
            };
        });

        try
        {
            var results = await dataStorage
                .ChangeReceiveRetryStatesAsync(changes, transaction: null, CancellationToken.None)
                .ConfigureAwait(false);
            for (var i = 0; i < results.Count; i++)
            {
                _RecordLease(run, results[i].IsApplied, keepLease: false);
                if (results[i].IsApplied)
                {
                    _outcomes.StateObservers.Notify(
                        MessageType.Subscribe,
                        rows[i],
                        StatusName.Scheduled,
                        isTerminal: false
                    );
                }
            }
        }
#pragma warning disable CA1031 // The rows stay leased either way: the retry pickup recovers them once their leases end.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            logger.ConsumeBatchAttemptAbandoned(exception, run.Descriptor.ResolvedConsumerIdentity, rows.Count);
        }
    }

    private static Exception _UnwrapCommitRollback(Exception exception)
    {
        return exception is UncommittedInboxCommitException uncommitted
            ? uncommitted.InnerException ?? uncommitted
            : exception;
    }

    /// <summary>
    /// Puts back the counters a planned failure moved in memory, before a later write of the same attempt is fenced on
    /// them. When the planned write never landed, the store still holds what the attempt read, so only those values let
    /// the next write through; when it did land, the fence refuses the next write instead of charging the row twice.
    /// </summary>
    private static void _RestorePlannedCounters(BatchSettlement? planned)
    {
        if (planned is null)
        {
            return;
        }

        foreach (var write in planned.Failed)
        {
            write.Message.Retries = write.OriginalRetries;
            write.Message.InlineAttempts = write.OriginalInlineAttempts;
        }
    }

    /// <summary>
    /// Ends an attempt that wrote no outcome: the rows it still holds are released and due at once, so a lost lease or
    /// a rolled-back commit does not hold the others for the whole dispatch timeout.
    /// </summary>
    private async Task _AbandonAsync(BatchRun run, List<MediumMessage> rows, Exception exception)
    {
        logger.ConsumeBatchAttemptAbandoned(exception, run.Descriptor.ResolvedConsumerIdentity, rows.Count);

        try
        {
            // The release is fenced on each row's lease and inbox attempt, so a row another node took is left alone.
            var results = await dataStorage
                .ReleaseReceiveLeasesAsync(rows, CancellationToken.None)
                .ConfigureAwait(false);
            foreach (var result in results)
            {
                _RecordLease(run, result.IsApplied, keepLease: false);
            }
        }
#pragma warning disable CA1031 // The rows stay leased either way: the retry pickup recovers them once their leases end.
        catch (Exception releaseException)
#pragma warning restore CA1031
        {
            logger.ConsumeBatchAttemptAbandoned(releaseException, run.Descriptor.ResolvedConsumerIdentity, rows.Count);
        }
    }

    // A retry pickup's dispatcher releases its claim after the attempt unless a write already ended the lease.
    private static void _RecordLease(BatchRun run, bool affected, bool keepLease)
    {
        run.ExecutionState?.RecordLeaseTransition(affected, keepLease);
    }

    private async Task _ReportSuccessAsync(MediumMessage row)
    {
        if (circuitBreakerStateManager is not null)
        {
            await circuitBreakerStateManager
                .ReportSuccessAsync(CircuitBreakerKeys.For(row), row.ProbeEpoch)
                .ConfigureAwait(false);
        }
    }

    // The circuit's transient-classification predicates see the handler's own exception, not the executor's wrapper.
    private async Task _ReportFailureAsync(MediumMessage row, Exception exception, CancellationToken cancellationToken)
    {
        if (circuitBreakerStateManager is not null)
        {
            await circuitBreakerStateManager
                .ReportFailureAsync(
                    CircuitBreakerKeys.For(row),
                    row.ProbeEpoch,
                    RetryExceptionClassifier.Unwrap(exception),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    private void _ReleaseProbe(MediumMessage row)
    {
        if (circuitBreakerStateManager is null)
        {
            return;
        }

        row.MarkProbeReleased();
        circuitBreakerStateManager.ReleaseHalfOpenProbe(CircuitBreakerKeys.For(row), row.ProbeEpoch);
    }

    private void _ReleaseProbes(IEnumerable<MediumMessage> rows)
    {
        foreach (var row in rows)
        {
            _ReleaseProbe(row);
        }
    }

    /// <summary>What every attempt of one batch dispatch shares.</summary>
    private sealed record BatchRun(
        ConsumerExecutorDescriptor Descriptor,
        ConsumeRetryBudget Budget,
        string? TenantId,
        ConsumeBatchCompletion? Completion,
        IServiceProvider DispatchServices,
        RetryExecutionState? ExecutionState,
        CancellationToken CancellationToken
    );

    /// <summary>A row that runs in the attempt, with its body read as the consumer's message type.</summary>
    private sealed record BatchMember(MediumMessage Row, object Instance);

    /// <summary>One handler call: the batch context, and each member's context in member order.</summary>
    private sealed record BatchInvocation(
        ConsumeBatchContext Batch,
        IReadOnlyList<ConsumeContext> Contexts,
        List<BatchMember> Members
    );

    /// <summary>How a returned handler's rows settle.</summary>
    private sealed record BatchSettlement(List<MediumMessage> Completed, List<FailureWrite> Failed);
}
