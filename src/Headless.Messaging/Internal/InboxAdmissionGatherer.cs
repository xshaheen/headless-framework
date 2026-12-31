// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.InteropServices;
using Headless.Messaging.Persistence;
using Headless.UnitOfWork;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Internal;

/// <summary>
/// Admits the deliveries one subscription of a batch consumer receives together in one inbox write, and gives each
/// delivery its own outcome once that write commits.
/// </summary>
/// <remarks>
/// <para>
/// There is no timer. A delivery that finds no write running for its key is written at once, so an idle consumer gains
/// no latency. Deliveries that arrive while a write runs wait for it and leave together as the next group, so groups
/// grow exactly when the store is the bottleneck, and a delivery waits for at most the writes ahead of it.
/// </para>
/// <para>
/// The first delivery of a group runs the group's write in its own flow, so the store's spans have a parent and no work
/// runs detached from a delivery.
/// </para>
/// </remarks>
/// <param name="storage">The store that admits the groups.</param>
/// <param name="backoffClock">Times the in-process retries of a failed write.</param>
/// <param name="logger">Logs the retries and the groups that are split.</param>
/// <param name="recordDeliveryFailure">
/// Counts one failure of the subscription and returns its failures in a row, which set the redelivery delay.
/// </param>
internal sealed class InboxAdmissionGatherer(
    IDataStorage storage,
    TimeProvider backoffClock,
    ILogger logger,
    Func<long> recordDeliveryFailure
)
{
    /// <summary>The most deliveries one write admits: what one client can have in admission at once.</summary>
    public const int MaxGroupSize = byte.MaxValue;

    /// <summary>
    /// The most payload characters one write carries, so a group of large messages cannot outgrow the command timeout. A
    /// single larger message is still written, alone.
    /// </summary>
    public const long MaxGroupContentLength = 4 * 1024 * 1024;

    /// <summary>
    /// How long one row's failed write may take before it says the store is stuck. A store refuses a row at once; what
    /// fails later waited for a connection, a lock, or a statement limit, which drivers report in many shapes.
    /// </summary>
    public static readonly TimeSpan SlowFailure = TimeSpan.FromSeconds(2);

    private readonly Dictionary<InboxAdmissionGroupKey, List<PendingAdmission>> _running = [];
    private readonly Lock _sync = new();

    /// <summary>Admits one delivery, alone or with the deliveries of the same key that wait beside it.</summary>
    /// <returns>The delivery's admission, or the failure that kept it out. It never throws a store's fault.</returns>
    public async ValueTask<GatheredAdmission> AdmitAsync(
        InboxAdmissionGroupKey key,
        MediumMessage message,
        CancellationToken hostShutdownToken
    )
    {
        // The store refuses a whole group for one invalid delivery, so such a delivery never joins one.
        try
        {
            InboxAdmissionValidation.Validate(
                key.MessageName,
                key.ConsumerIdentity,
                key.ContractVersion,
                message,
                generation: 0
            );
        }
        catch (ArgumentException exception)
        {
            return new GatheredAdmission(Result: null, exception, Reports: true, recordDeliveryFailure());
        }

        var own = new PendingAdmission(message);
        bool leads;
        lock (_sync)
        {
            ref var waiting = ref CollectionsMarshal.GetValueRefOrAddDefault(_running, key, out var writing);
            waiting ??= [];
            waiting.Add(own);
            leads = !writing;
        }

        // A delivery that waited gets its outcome from the group that took it, or is told to lead the next group.
        if (!leads && await own.Outcome.Task.ConfigureAwait(false) is { } outcome)
        {
            return outcome;
        }

        var group = _TakeGroup(key);
        try
        {
            var (outcomes, handsBackWaiting) = await _AdmitGroupAsync(key, group, hostShutdownToken)
                .ConfigureAwait(false);
            _RecordFailures(outcomes);
            if (handsBackWaiting)
            {
                // The deliveries behind this group would each wait out the same failure, one group after another.
                _FailWaiting(key, outcomes[^1] with { Reports = false });
            }

            for (var i = 1; i < group.Count; i++)
            {
                group[i].Outcome.SetResult(outcomes[i]);
            }

            return outcomes[0];
        }
        finally
        {
            _PassLead(key);
        }
    }

    // The leader is always the oldest waiting delivery, so it is the first row of the group it takes.
    private List<PendingAdmission> _TakeGroup(InboxAdmissionGroupKey key)
    {
        lock (_sync)
        {
            var waiting = _running[key];
            var count = 0;
            var contentLength = 0L;
            while (count < waiting.Count && count < MaxGroupSize)
            {
                contentLength += waiting[count].Message.Content.Length;
                if (count > 0 && contentLength > MaxGroupContentLength)
                {
                    break;
                }

                count++;
            }

            var group = waiting.GetRange(0, count);
            waiting.RemoveRange(0, count);

            return group;
        }
    }

    private void _FailWaiting(InboxAdmissionGroupKey key, GatheredAdmission outcome)
    {
        lock (_sync)
        {
            var waiting = _running[key];
            foreach (var pending in waiting)
            {
                pending.Outcome.SetResult(outcome);
            }

            waiting.Clear();
        }
    }

    private void _PassLead(InboxAdmissionGroupKey key)
    {
        lock (_sync)
        {
            var waiting = _running[key];
            if (waiting.Count > 0)
            {
                waiting[0].Outcome.SetResult(null);
            }
            else
            {
                _running.Remove(key);
            }
        }
    }

    /// <summary>
    /// Admits one group. <c>HandsBackWaiting</c> says its last delivery failed because the store is away or the host
    /// stops, which the deliveries behind the group would meet as well.
    /// </summary>
    private async ValueTask<(GatheredAdmission[] Outcomes, bool HandsBackWaiting)> _AdmitGroupAsync(
        InboxAdmissionGroupKey key,
        List<PendingAdmission> group,
        CancellationToken hostShutdownToken
    )
    {
        var messages = group.ConvertAll(static pending => pending.Message);
        try
        {
            var results = await InboxAdmissionRetry
                .RunAsync(
                    () => _WriteAsync(key, messages),
                    messages[0].Origin.Id,
                    backoffClock,
                    logger,
                    hostShutdownToken
                )
                .ConfigureAwait(false);

            return (
                [.. results.Select(static result => new GatheredAdmission(result, Failure: null, Reports: false))],
                HandsBackWaiting: false
            );
        }
#pragma warning disable CA1031 // The fault is every member's outcome: each delivery rethrows it on its own path, which rejects it.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // An outage fails every row alike, and a stopping host hands them all back. Any other fault can come from one
            // row the store refuses, which must not hold its neighbours back.
            if (
                messages.Count == 1
                || hostShutdownToken.IsCancellationRequested
                || CircuitBreakerDefaults.IsTransient(exception)
            )
            {
                return (
                    _FailAll(messages.Count, exception),
                    hostShutdownToken.IsCancellationRequested || _IsOutage(exception)
                );
            }

            // A SQL Server command timeout is not transient, so it splits the group: a group too heavy for the
            // timeout still gets in row by row, and a stalled store ends the split at its first row.
            logger.InboxGroupAdmissionSplit(exception, messages.Count, LogSanitizer.Sanitize(key.ConsumerIdentity));

            return await _AdmitOneByOneAsync(key, messages, hostShutdownToken).ConfigureAwait(false);
        }
    }

    /// <summary>Admits each row of a refused group alone, once, in order, so only the rows at fault fail.</summary>
    private async ValueTask<(GatheredAdmission[] Outcomes, bool HandsBackWaiting)> _AdmitOneByOneAsync(
        InboxAdmissionGroupKey key,
        List<MediumMessage> messages,
        CancellationToken hostShutdownToken
    )
    {
        var outcomes = new GatheredAdmission[messages.Count];
        var stored = false;
        for (var i = 0; i < outcomes.Length; i++)
        {
            var startedAt = backoffClock.GetTimestamp();
            try
            {
                hostShutdownToken.ThrowIfCancellationRequested();
                var result = (await _WriteAsync(key, [messages[i]]).ConfigureAwait(false))[0];
                outcomes[i] = new GatheredAdmission(result, Failure: null, Reports: false);
                stored = true;
            }
#pragma warning disable CA1031 // The fault is this row's outcome: its delivery rethrows it on its own path, which rejects it.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                if (
                    hostShutdownToken.IsCancellationRequested
                    || _IsOutage(exception)
                    || backoffClock.GetElapsedTime(startedAt) >= SlowFailure
                )
                {
                    // The store went away meanwhile, so trying the rest would wait out one timeout per row; or the host
                    // stops, which has no time for them.
                    _FailAll(outcomes.Length - i, exception).CopyTo(outcomes, i);
                    if (!stored)
                    {
                        _Silence(outcomes.AsSpan(0, i));
                    }

                    return (outcomes, HandsBackWaiting: true);
                }

                outcomes[i] = new GatheredAdmission(Result: null, exception, Reports: true);
            }
        }

        if (!stored)
        {
            // No row got in, so the store failed and not the rows: that is one failure.
            _Silence(outcomes.AsSpan(1));
        }

        return (outcomes, HandsBackWaiting: false);
    }

    private static bool _IsOutage(Exception exception) =>
        CircuitBreakerDefaults.IsTransient(exception) || RelationalFaults.IsClientTimeout(exception);

    /// <summary>
    /// Counts the reported failures before any delivery hears of them, so every failed one waits as long before its
    /// redelivery.
    /// </summary>
    private void _RecordFailures(GatheredAdmission[] outcomes)
    {
        var failuresInARow = 0L;
        foreach (var outcome in outcomes)
        {
            if (outcome.Reports)
            {
                failuresInARow = recordDeliveryFailure();
            }
        }

        for (var i = 0; i < outcomes.Length; i++)
        {
            if (outcomes[i].Failure is not null)
            {
                outcomes[i] = outcomes[i] with { FailuresInARow = failuresInARow };
            }
        }
    }

    private static void _Silence(Span<GatheredAdmission> outcomes)
    {
        for (var i = 0; i < outcomes.Length; i++)
        {
            outcomes[i] = outcomes[i] with { Reports = false };
        }
    }

    private static GatheredAdmission[] _FailAll(int count, Exception exception)
    {
        var outcomes = new GatheredAdmission[count];
        for (var i = 0; i < count; i++)
        {
            outcomes[i] = new GatheredAdmission(Result: null, exception, Reports: i == 0);
        }

        return outcomes;
    }

    // Never cancelled by the stop: a write cut off after it committed would hand stored rows back to the broker.
    private async ValueTask<IReadOnlyList<InboxAdmissionResult>> _WriteAsync(
        InboxAdmissionGroupKey key,
        List<MediumMessage> messages
    )
    {
        var results = await storage
            .AdmitReceivedMessagesAsync(
                key.MessageName,
                key.ConsumerIdentity,
                key.ContractVersion,
                messages,
                key.InboxRetention,
                CancellationToken.None
            )
            .ConfigureAwait(false);

        // Acknowledging a delivery on another row's outcome would lose it, so a storage that miscounts fails the group.
        return results.Count == messages.Count
            ? results
            : throw new InvalidOperationException(
                $"The storage returned {results.Count.ToString(CultureInfo.InvariantCulture)} admission results for {messages.Count.ToString(CultureInfo.InvariantCulture)} messages."
            );
    }

    private sealed class PendingAdmission(MediumMessage message)
    {
        public MediumMessage Message { get; } = message;

        /// <summary>The outcome from the group that took this delivery, or <see langword="null"/> to lead the next group.</summary>
        public TaskCompletionSource<GatheredAdmission?> Outcome { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

/// <summary>What deliveries must share to be admitted in one write.</summary>
/// <param name="MessageName">The message name.</param>
/// <param name="ConsumerIdentity">The batch consumer.</param>
/// <param name="ContractVersion">The contract version the deliveries carry.</param>
/// <param name="InboxRetention">The consumer's inbox retention.</param>
/// <param name="CircuitEpoch">
/// The circuit epoch the deliveries were let in under. It keeps a half-open probe out of a group of older deliveries: the
/// circuit ignores a failure reported under an older epoch, so such a group could fail without reopening it.
/// </param>
internal readonly record struct InboxAdmissionGroupKey(
    string MessageName,
    string ConsumerIdentity,
    string ContractVersion,
    TimeSpan? InboxRetention,
    long CircuitEpoch
);

/// <summary>One delivery's outcome of a gathered admission: its result, or the failure that kept it out.</summary>
/// <param name="Result">The delivery's admission; <see langword="null"/> when it failed.</param>
/// <param name="Failure">Why the delivery was not admitted.</param>
/// <param name="Reports">
/// Whether this delivery reports the failure to the circuit. A write that failed for a whole group is one failure, so one
/// member reports it.
/// </param>
/// <param name="FailuresInARow">
/// The subscription's failures in a row, this one included, which set the redelivery delay; zero for an admitted delivery.
/// </param>
internal readonly record struct GatheredAdmission(
    InboxAdmissionResult? Result,
    Exception? Failure,
    bool Reports,
    long FailuresInARow = 0
);
