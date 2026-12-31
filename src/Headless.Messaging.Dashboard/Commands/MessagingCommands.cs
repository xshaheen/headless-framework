// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Security.Claims;
using Headless.Checks;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Messaging.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using CircuitRefusals = (string? Reset, string? ForceOpen);
using ReceivedRefusals = (string? ReExecute, string? Discard, string? Purge, string? Hold, string? Release);
using ScheduledRefusals = (string? DispatchNow, string? Revoke);

namespace Headless.Messaging.Dashboard;

/// <summary>
/// The Messaging module's commands: Re-execute, Discard, Purge, Hold, and Release on a received row; Re-send, Delete, Dispatch
/// now, and Revoke on a published row; Reset and Force open on a circuit; and Reset back-pressure on a node.
/// Re-execute, Purge, Re-send, and Delete also run over a filter as Operations.
/// </summary>
/// <remarks>
/// <para>
/// The shell enforces each command's permission, confirmation, and reason before this class runs, so this class
/// checks the command's rule against the stored row, applies it through the store's audited operations, and maps the
/// store's outcome to a row result. A call on one object that the rule refuses changes nothing and answers with the
/// refusal, which the shell returns as <c>409</c>.
/// </para>
/// <para>
/// Every storage write runs as the signed-in operator, whom the store records on its receipt. A user with no stable
/// name cannot be recorded, so the storage commands refuse them. A circuit and a node's back-pressure live in this
/// node's memory: their commands act here and write no receipt, and the shell's operator log records them.
/// </para>
/// </remarks>
internal sealed class MessagingCommands(
    MessagingStores stores,
    MessagingSources sources,
    IServiceProvider services,
    TimeSpan searchTimeout
)
{
    /// <summary>What the operator log records in place of a content or correlation id the operator searched for.</summary>
    internal const string RedactedSearch = "(redacted)";

    /// <summary>The refusal of a confirm whose search ran out of time before it counted its scope.</summary>
    internal const string SearchConfirmOutOfTime =
        "The search ran out of time before it counted every matching message, so nothing was confirmed. Narrow the "
        + "filters or the time range, then confirm again.";

    /// <summary>The refusal of a chunk whose search ran out of time before it read the chunk's rows.</summary>
    internal const string SearchChunkOutOfTime =
        "The search ran out of time before it found the next rows, so the Operation stopped incomplete: no row it had "
        + "not reached was changed. Narrow the filters, then run it again.";

    /// <summary>The refusal of an Operation over a content search from a user without the payload permission.</summary>
    internal const string ContentOperationNeedsPayload =
        "Needs payload permission: an Operation over a content search reads stored message bodies.";

    internal const string NeedsNamedOperator = "Sign in with a named account";
    internal const string Gone = "Gone";
    internal const string OtherNode = "Served by another node";
    internal const string StillProcessing = "Still processing";
    internal const string ReplayLostConsumer = "Its consumer is gone — discard it";
    internal const string ReleaseFirst = "Release first";
    internal const string HeldReleaseFirst = "Held — release first";
    internal const string AlreadyHeld = "Already held";
    internal const string NotHeld = "Not held";
    internal const string NotFailed = "Not failed";
    internal const string ParksNoKey = "Parks no key";
    internal const string KeyParked = "Parks its key — re-execute or discard it first";
    internal const string Changed = "Changed since it was read";
    internal const string OperationIdUsed = "Operation id already used";
    internal const string NotSupportedForOutboxes = "Not supported for additional outboxes";
    internal const string NotSupportedByStore = "Not supported by this store";
    internal const string NotScheduled = "Not a pending scheduled delivery";
    internal const string Leased = "Leased by a node — try again shortly";
    internal const string OnePodOnly = "Acts on one pod; Kubernetes discovery addresses a Service";
    internal const string UnknownCircuit = "Unknown circuit";
    internal const string AlreadyClosed = "Already closed";
    internal const string AlreadyOpen = "Already open";
    internal const string NoRetryProcessor = "No retry processor on this node";
    internal const string NotBackedOff = "Not backed off";

    private const string _Prefix = MessagingDashboardOptions.ModuleId + ".";

    public const string ReExecuteId = _Prefix + "re-execute";
    public const string DiscardId = _Prefix + "discard";
    public const string PurgeId = _Prefix + "purge";
    public const string HoldId = _Prefix + "hold";
    public const string ReleaseId = _Prefix + "release";
    public const string ResendId = _Prefix + "re-send";
    public const string DeleteId = _Prefix + "delete";
    public const string DispatchNowId = _Prefix + "dispatch-now";
    public const string RevokeId = _Prefix + "revoke";
    public const string ResetCircuitId = _Prefix + "reset-circuit";
    public const string ForceOpenCircuitId = _Prefix + "force-open";
    public const string ResetBackpressureId = _Prefix + "reset-backpressure";

    private static readonly ClaimsPrincipal _Nobody = new(new ClaimsIdentity());

    private readonly MessagingStores _stores = Argument.IsNotNull(stores);
    private readonly MessagingSources _sources = Argument.IsNotNull(sources);
    private readonly IServiceProvider _services = Argument.IsNotNull(services);
    private readonly TimeSpan _searchTimeout = Argument.IsPositive(searchTimeout);

    // Kubernetes discovery is the one provider that registers no current-node identity, because it addresses each
    // node by its Service; a Service spreads requests over its pods, so a call cannot choose the pod it acts on.
    private readonly Lazy<bool> _onKubernetes = new(() =>
        services.GetService<INodeDiscoveryProvider>() is not null && services.GetService<CurrentNodeIdentity>() is null
    );

    public static IReadOnlyList<DashboardCommand> All { get; } =
    [
        new()
        {
            Id = ReExecuteId,
            Label = "Re-execute",
            ObjectKind = MessagingViews.ReceivedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = DiscardId,
            Label = "Discard",
            ObjectKind = MessagingViews.ReceivedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = PurgeId,
            Label = "Purge",
            ObjectKind = MessagingViews.ReceivedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = HoldId,
            Label = "Hold",
            ObjectKind = MessagingViews.ReceivedKind,
            InverseCommandId = ReleaseId,
        },
        new()
        {
            Id = ReleaseId,
            Label = "Release",
            ObjectKind = MessagingViews.ReceivedKind,
            InverseCommandId = HoldId,
        },
        new()
        {
            Id = ResendId,
            Label = "Re-send",
            ObjectKind = MessagingViews.PublishedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = DeleteId,
            Label = "Delete",
            ObjectKind = MessagingViews.PublishedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = DispatchNowId,
            Label = "Dispatch now",
            ObjectKind = MessagingViews.PublishedKind,
        },
        new()
        {
            Id = RevokeId,
            Label = "Revoke",
            ObjectKind = MessagingViews.PublishedKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = ResetCircuitId,
            Label = "Reset circuit",
            ObjectKind = MessagingViews.CircuitKind,
        },
        new()
        {
            Id = ForceOpenCircuitId,
            Label = "Force open",
            ObjectKind = MessagingViews.CircuitKind,
            Confirmation = DashboardConfirmation.Confirm,
        },
        new()
        {
            Id = ResetBackpressureId,
            Label = "Reset back-pressure",
            ObjectKind = MessagingViews.NodeKind,
        },
    ];

    // Each command id resolves to its apply path once, so adding a command is one entry here, not another branch in
    // each method that switches on the id.
    private static readonly FrozenDictionary<string, CommandHandler> _Handlers = new Dictionary<string, CommandHandler>(
        StringComparer.Ordinal
    )
    {
        [ReExecuteId] = _Received(
            static rules => rules.ReExecute,
            static (inbox, write, token) => inbox.ForceReprocessAsync(write, token),
            keepsRow: true,
            (MessageType.Subscribe, MessageOperationKind.ReExecute)
        ),
        [DiscardId] = _Received(
            static rules => rules.Discard,
            static (inbox, write, token) => inbox.DiscardAsync(write, token),
            keepsRow: true
        ),
        [PurgeId] = _Received(
            static rules => rules.Purge,
            static (inbox, write, token) => inbox.PurgeAsync(write, token),
            keepsRow: false,
            (MessageType.Subscribe, MessageOperationKind.Delete)
        ),
        [HoldId] = _Received(
            static rules => rules.Hold,
            static (inbox, write, token) => inbox.HoldAsync(write, token),
            keepsRow: true
        ),
        [ReleaseId] = _Received(
            static rules => rules.Release,
            static (inbox, write, token) => inbox.ReleaseHoldAsync(write, token),
            keepsRow: true
        ),
        [ResendId] = new(
            NeedsOperator: true,
            static (self, request, authorization, id, token) =>
                self._ApplyToPublishedAsync(request, authorization!, id, isResend: true, token),
            (MessageType.Publish, MessageOperationKind.Resend)
        ),
        [DeleteId] = new(
            NeedsOperator: true,
            static (self, request, authorization, id, token) =>
                self._ApplyToPublishedAsync(request, authorization!, id, isResend: false, token),
            (MessageType.Publish, MessageOperationKind.Delete)
        ),
        [DispatchNowId] = _Scheduled(
            static rules => rules.DispatchNow,
            static (operations, write, token) => operations.DispatchNowAsync(write, token),
            keepsRow: true
        ),
        [RevokeId] = _Scheduled(
            static rules => rules.Revoke,
            static (operations, write, token) => operations.RevokeAsync(write, token),
            keepsRow: false
        ),
        [ResetCircuitId] = _Circuit(
            static rules => rules.Reset,
            static (monitor, key, token) => monitor.ResetAsync(key, token),
            AlreadyClosed
        ),
        [ForceOpenCircuitId] = _Circuit(
            static rules => rules.ForceOpen,
            static (monitor, key, token) => monitor.ForceOpenAsync(key, token),
            AlreadyOpen
        ),
        [ResetBackpressureId] = new(NeedsOperator: false, static (self, _, _, id, token) =>
            self._ApplyToNodeAsync(id, token)
        ),
    }.ToFrozenDictionary(StringComparer.Ordinal);

    public async Task<IReadOnlyList<DashboardCommandAvailability>> GetAllowedAsync(
        IReadOnlyList<ObjectRef> targets,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var answers = new List<DashboardCommandAvailability>(targets.Count * 4);
        var authority = DashboardOperatorAuthority.Resolve(user ?? _Nobody);

        foreach (var target in targets)
        {
            if (!string.Equals(target.Module, MessagingDashboardOptions.ModuleId, StringComparison.Ordinal))
            {
                continue;
            }

            switch (target.Kind)
            {
                case MessagingViews.ReceivedKind:
                {
                    var (reExecute, discard, purge, hold, release) = authority.IsSuccess
                        ? await _ReceivedRefusalsAsync(target, cancellationToken).ConfigureAwait(false)
                        : (
                            NeedsNamedOperator,
                            NeedsNamedOperator,
                            NeedsNamedOperator,
                            NeedsNamedOperator,
                            NeedsNamedOperator
                        );
                    answers.Add(_Answer(target, ReExecuteId, reExecute));
                    answers.Add(_Answer(target, DiscardId, discard));
                    answers.Add(_Answer(target, PurgeId, purge));
                    answers.Add(_Answer(target, HoldId, hold));
                    answers.Add(_Answer(target, ReleaseId, release));

                    break;
                }
                case MessagingViews.PublishedKind:
                {
                    var (resend, delete, dispatchNow, revoke) = authority.IsSuccess
                        ? await _PublishedRefusalsAsync(target, user!, cancellationToken).ConfigureAwait(false)
                        : (NeedsNamedOperator, NeedsNamedOperator, NeedsNamedOperator, NeedsNamedOperator);
                    answers.Add(_Answer(target, ResendId, resend));
                    answers.Add(_Answer(target, DeleteId, delete));
                    answers.Add(_Answer(target, DispatchNowId, dispatchNow));
                    answers.Add(_Answer(target, RevokeId, revoke));

                    break;
                }
                case MessagingViews.CircuitKind:
                {
                    var (reset, forceOpen) = _CircuitRefusals(target.Id);
                    answers.Add(_Answer(target, ResetCircuitId, reset));
                    answers.Add(_Answer(target, ForceOpenCircuitId, forceOpen));

                    break;
                }
                case MessagingViews.NodeKind:
                {
                    answers.Add(_Answer(target, ResetBackpressureId, _BackpressureRefusal(target.Id)));

                    break;
                }
            }
        }

        return answers;
    }

    public async Task<DashboardCommandResult> ExecuteAsync(
        DashboardCommandRequest request,
        CancellationToken cancellationToken
    )
    {
        var rows = new List<DashboardRowResult>(request.Ids.Count);
        var authority = DashboardOperatorAuthority.Resolve(request.User);

        foreach (var id in request.Ids)
        {
            var (row, refused) = await _ApplyAsync(request, authority, id, cancellationToken).ConfigureAwait(false);

            // A call on one object the rule refuses answers as a refusal: nothing changed, and the caller learns why.
            if (refused && request.Ids.Count == 1)
            {
                return new DashboardCommandResult { Rows = [row], Refusal = row.Reason };
            }

            rows.Add(row);
        }

        return new DashboardCommandResult { Rows = rows };
    }

    /// <summary>
    /// Freezes Re-execute, Purge, Re-send, or Delete over a filter: the exact count up to one past the limit, a sample,
    /// and a mark holding the store's latest change marker, past which no row joins the scope.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The command does not run over a filter, the filter is malformed or names an unknown store, a received-row
    /// command names an additional outbox (which holds no received rows), a published-row command names an additional
    /// outbox without outbox write support, or the selected store does not support the required operations API.
    /// </exception>
    public async Task<DashboardOperationScope> PrepareAsync(
        DashboardOperationScopeRequest request,
        CancellationToken cancellationToken
    )
    {
        var (type, kind) = _OperationKind(request.CommandId);
        var (store, filter) = _ParseFilter(type, request.Filter);
        _ThrowWhenSearchingContent(filter, request.CanReadPayload);

        if (!_TryGetOperationsApi(store, type, out var inbox, out var published))
        {
            throw new ArgumentException(NotSupportedByStore, nameof(request));
        }

        CancellationTokenSource? deadline = null;

        try
        {
            var highWater = await store
                .Storage.GetLatestMessageChangeMarkerAsync(cancellationToken)
                .ConfigureAwait(false);
            var scope = _Scope(type, kind, filter, highWater ?? DateTimeOffset.MinValue);

            // A search reads every row its other filters leave, as the list's does, so it gets the list's search time; a
            // count it could not finish is refused rather than confirmed short.
            deadline = _SearchDeadline(filter, cancellationToken);

            return await _PrepareAsync(
                    request,
                    store,
                    type,
                    inbox,
                    published,
                    scope,
                    filter,
                    deadline?.Token ?? cancellationToken
                )
                .ConfigureAwait(false);
        }
        catch (NotSupportedException exception)
        {
            throw new ArgumentException(NotSupportedByStore, nameof(request), exception);
        }
        catch (Exception exception) when (_IsSearchTimeout(exception, deadline, cancellationToken))
        {
            throw new ArgumentException(SearchConfirmOutOfTime, nameof(request), exception);
        }
        finally
        {
            deadline?.Dispose();
        }
    }

    private async Task<DashboardOperationScope> _PrepareAsync(
        DashboardOperationScopeRequest request,
        MessagingStore store,
        MessageType type,
        IInboxOperationsApi? inbox,
        IPublishedOperationsApi? published,
        MessageOperationScope scope,
        MessagingListScope filter,
        CancellationToken cancellationToken
    )
    {
        var count =
            type == MessageType.Subscribe
                ? await inbox!
                    .CountOperationScopeAsync(scope, request.CountLimit, cancellationToken)
                    .ConfigureAwait(false)
                : await published!
                    .CountOperationScopeAsync(scope, request.CountLimit, cancellationToken)
                    .ConfigureAwait(false);
        var first = await _ReadScopeAsync(
                inbox,
                published,
                type,
                scope,
                after: null,
                Math.Clamp(request.SampleSize, 1, MessageOperationChunk.MaxChunkSize),
                cancellationToken
            )
            .ConfigureAwait(false);
        var sample = new List<DashboardObject>(first.Targets.Count);

        foreach (var target in first.Targets)
        {
            var id = new MessagingObjectId(_stores.NodeName, store.Name, target.StorageId);

            if (await _sources.FindAsync(type, id, cancellationToken).ConfigureAwait(false) is { } found)
            {
                sample.Add(MessagingViews.ToObject(type, found.Id, found.Message));
            }
        }

        return new DashboardOperationScope
        {
            Count = count.Capped ? (long)request.CountLimit + 1 : count.Count,
            Sample = sample,
            HighWaterMark = scope.HighWaterMark.UtcTicks.ToString(CultureInfo.InvariantCulture),
            LoggedFilter = _LoggedFilter(filter),
        };
    }

    /// <summary>
    /// Runs the next chunk of a frozen scope. Each write is conditional on the state the scope read returned: a
    /// received row's incarnation and status, a published row's change marker. So a row an earlier chunk, a concurrent
    /// chunk on another node, or an earlier run of the Operation changed is skipped, never written twice.
    /// </summary>
    /// <exception cref="ArgumentException">The mark, the cursor, or the filter is not one this module returned.</exception>
    public async Task<DashboardOperationChunk> RunChunkAsync(
        DashboardOperationChunkRequest request,
        CancellationToken cancellationToken
    )
    {
        var (type, kind) = _OperationKind(request.CommandId);
        var (store, filter) = _ParseFilter(type, request.Filter);
        _ThrowWhenSearchingContent(filter, request.CanReadPayload);

        if (!_TryGetOperationsApi(store, type, out var inbox, out var published))
        {
            throw new ArgumentException(NotSupportedByStore, nameof(request));
        }

        var scope = _Scope(type, kind, filter, _ParseMark(request.HighWaterMark));
        Guid? after = null;

        if (request.Cursor is { } value)
        {
            after = Guid.TryParseExact(value, "D", out var parsed)
                ? parsed
                : throw new ArgumentException($"'{value}' is not a Messaging Operation cursor.", nameof(request));
        }

        MessageOperationChunk chunk;

        // Each chunk reads its rows again with the search, so a row is acted on only while it still matches. The read
        // gets the list's search time; one out of time changes nothing and stops the Operation with that said.
        using (var deadline = _SearchDeadline(filter, cancellationToken))
        {
            try
            {
                chunk = await _ReadScopeAsync(
                        inbox,
                        published,
                        type,
                        scope,
                        after,
                        Math.Clamp(request.ChunkSize, 1, MessageOperationChunk.MaxChunkSize),
                        deadline?.Token ?? cancellationToken
                    )
                    .ConfigureAwait(false);
            }
            catch (NotSupportedException exception)
            {
                throw new ArgumentException(NotSupportedByStore, nameof(request), exception);
            }
            catch (Exception exception) when (_IsSearchTimeout(exception, deadline, cancellationToken))
            {
                throw new ArgumentException(SearchChunkOutOfTime, nameof(request), exception);
            }
        }

        var rows = new List<DashboardRowResult>(chunk.Targets.Count);
        var authority = DashboardOperatorAuthority.Resolve(request.User);

        if (!authority.IsSuccess)
        {
            // Every row would be refused the same way, so the Operation stops here instead of walking its whole scope.
            foreach (var target in chunk.Targets)
            {
                rows.Add(_Skipped(_RowId(store, target.StorageId), NeedsNamedOperator));
            }

            return new DashboardOperationChunk { Rows = rows, NextCursor = null };
        }

        foreach (var target in chunk.Targets)
        {
            rows.Add(
                await _ApplyOperationAsync(
                        store,
                        kind,
                        type,
                        target,
                        request.Reason,
                        authority.Authorization,
                        cancellationToken
                    )
                    .ConfigureAwait(false)
            );
        }

        return new DashboardOperationChunk { Rows = rows, NextCursor = chunk.Next?.ToString("D") };
    }

    // The rows an Operation keeps reach the streams through the change reader, which every node runs over the shared
    // stores; a read-back per row here would double the chunk's round trips for a change the reader delivers anyway.
    // The reader never sees a deleted row, so its removal, which needs no read, is published here.
    private async Task<DashboardRowResult> _ApplyOperationAsync(
        MessagingStore store,
        MessageOperationKind kind,
        MessageType type,
        MessageOperationTarget target,
        string? reason,
        OperatorAuthorizationContext authorization,
        CancellationToken cancellationToken
    )
    {
        var id = _RowId(store, target.StorageId);

        try
        {
            InboxOperationOutcome outcome;

            if (type == MessageType.Subscribe)
            {
                var inbox = store.Storage.GetInboxOperationsApi();
                var write = new InboxOperationRequest(
                    Guid.CreateVersion7(),
                    target.IncarnationId,
                    target.Status,
                    reason,
                    authorization
                );
                var result =
                    kind == MessageOperationKind.ReExecute
                        ? await inbox.ForceReprocessAsync(write, cancellationToken).ConfigureAwait(false)
                        : await inbox.PurgeAsync(write, cancellationToken).ConfigureAwait(false);
                outcome = result.Outcome;
            }
            else
            {
                var write = new PublishedOperationRequest(
                    Guid.CreateVersion7(),
                    target.StorageId,
                    target.ChangedAt,
                    reason,
                    authorization
                );
                var (published, receiptFailure) = await _WritePublishedAsync(
                        store,
                        kind == MessageOperationKind.Resend,
                        write,
                        id,
                        cancellationToken
                    )
                    .ConfigureAwait(false);

                if (kind == MessageOperationKind.Delete && published.Outcome == InboxOperationOutcome.Applied)
                {
                    _PublishRemoved(type, target.StorageId, store);
                }

                return _PublishedRow(id, published, receiptFailure);
            }

            if (outcome != InboxOperationOutcome.Applied)
            {
                return _Skipped(id, _OutcomeReason(outcome));
            }

            if (kind == MessageOperationKind.Delete)
            {
                _PublishRemoved(type, target.StorageId, store);
            }

            return _Done(id);
        }
        catch (NotSupportedException)
        {
            return _Skipped(id, _NotSupportedReason(store));
        }
#pragma warning disable CA1031 // One row's failure, such as a failed receipt write, is reported on that row; the Operation runs on.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            return _Failure(id, exception);
        }
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyAsync(
        DashboardCommandRequest request,
        OperatorAuthorityResult authority,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (!_Handlers.TryGetValue(request.CommandId, out var handler))
        {
            return authority.IsSuccess
                ? (_Failed(id, $"Unknown command '{request.CommandId}'"), true)
                : (_Skipped(id, NeedsNamedOperator), true);
        }

        // A circuit or a node's back-pressure lives in this node's memory and writes no receipt, so its command needs
        // no named operator, and its failure reaches the shell as it is.
        if (!handler.NeedsOperator)
        {
            return await handler.ApplyAsync(this, request, null, id, cancellationToken).ConfigureAwait(false);
        }

        if (!authority.IsSuccess)
        {
            return (_Skipped(id, NeedsNamedOperator), true);
        }

        try
        {
            return await handler
                .ApplyAsync(this, request, authority.Authorization, id, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (NotSupportedException)
        {
            return (_Skipped(id, _NotSupportedReason(id)), true);
        }
#pragma warning disable CA1031 // A failed write is reported on its row so the shell answers and logs it, instead of a 500.
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            // Not a refusal: the store may have written part of the change, such as the row without its receipt, so
            // the call answers with the failure and the shell's operator log records the attempt.
            return (_Failure(id, exception), false);
        }
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyToReceivedAsync(
        DashboardCommandRequest request,
        OperatorAuthorizationContext authorization,
        string id,
        Func<ReceivedRefusals, string?> rule,
        Func<IInboxOperationsApi, InboxOperationRequest, CancellationToken, ValueTask<InboxOperationResult>> writeAsync,
        bool keepsRow,
        CancellationToken cancellationToken
    )
    {
        var (found, view, refusal) = await _ReadReceivedAsync(id, cancellationToken).ConfigureAwait(false);
        refusal ??= rule(_ReceivedRules(view!));

        if (refusal is not null)
        {
            return (_Skipped(id, refusal), true);
        }

        var (_, objectId, store, _) = found!.Value;
        var inbox = store.Storage.GetInboxOperationsApi();
        var write = new InboxOperationRequest(
            Guid.CreateVersion7(),
            view!.IncarnationId!.Value,
            view.StatusName,
            request.Reason,
            authorization
        );
        var result = await writeAsync(inbox, write, cancellationToken).ConfigureAwait(false);

        if (result.Outcome != InboxOperationOutcome.Applied)
        {
            return (_Skipped(id, _OutcomeReason(result.Outcome)), true);
        }

        if (keepsRow)
        {
            _Publish(MessageType.Subscribe, objectId.StorageId, view.MessageId, store);
        }
        else
        {
            _PublishRemoved(MessageType.Subscribe, objectId.StorageId, store);
        }

        if (result.ChildStorageId is { } child)
        {
            _Publish(MessageType.Subscribe, child, view.MessageId, store);
        }

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyToPublishedAsync(
        DashboardCommandRequest request,
        OperatorAuthorizationContext authorization,
        string id,
        bool isResend,
        CancellationToken cancellationToken
    )
    {
        var (found, view, refusal) = await _ReadPublishedAsync(id, cancellationToken).ConfigureAwait(false);

        if (refusal is null)
        {
            var (resend, delete) = _PublishedRules(view!);
            refusal = isResend ? resend : delete;
        }

        if (refusal is not null)
        {
            return (_Skipped(id, refusal), true);
        }

        var (_, objectId, store, _) = found!.Value;
        var write = new PublishedOperationRequest(
            Guid.CreateVersion7(),
            objectId.StorageId,
            view!.ChangedAt,
            request.Reason,
            authorization
        );
        var (result, receiptFailure) = await _WritePublishedAsync(store, isResend, write, id, cancellationToken)
            .ConfigureAwait(false);

        if (result.Outcome != InboxOperationOutcome.Applied)
        {
            return (_PublishedRow(id, result, receiptFailure), true);
        }

        if (isResend)
        {
            _Publish(MessageType.Publish, objectId.StorageId, view.MessageId, store);
        }
        else
        {
            _PublishRemoved(MessageType.Publish, objectId.StorageId, store);
        }

        return (_PublishedRow(id, result, receiptFailure), false);
    }

    /// <summary>
    /// Re-sends or deletes a published row. The main store writes the row and its receipt in one transaction. An
    /// additional outbox holds no ledger: the row changes there, then the receipt goes to the main store tagged with
    /// the outbox's name. The two databases are not written atomically, so a receipt that fails to write leaves the
    /// change in place and is returned beside the outcome instead of thrown.
    /// </summary>
    /// <exception cref="NotSupportedException">The outbox's storage cannot apply a write without its receipt.</exception>
    private async Task<(PublishedOperationResult Result, string? ReceiptFailure)> _WritePublishedAsync(
        MessagingStore store,
        bool isResend,
        PublishedOperationRequest write,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (store.HoldsReceived)
        {
            var published = store.Storage.GetPublishedOperationsApi();
            var result = isResend
                ? await published.ResendAsync(write, cancellationToken).ConfigureAwait(false)
                : await published.PurgeAsync(write, cancellationToken).ConfigureAwait(false);

            return (result, null);
        }

        if (
            store.Storage is not IAdditionalOutboxOperations outbox
            || _stores.Primary.Storage is not IAdditionalOutboxOperations ledger
        )
        {
            throw new NotSupportedException("The storage cannot apply an additional outbox's published operation.");
        }

        var applied = await outbox
            .ApplyPublishedWithoutReceiptAsync(
                isResend ? MessagingOperationType.Resend : MessagingOperationType.Purge,
                write,
                cancellationToken
            )
            .ConfigureAwait(false);

        try
        {
            // Not the caller's token: the row already changed, so a caller that leaves must not cost its receipt.
            await ledger.RecordOutboxReceiptAsync(store.Name, applied, CancellationToken.None).ConfigureAwait(false);

            return (applied, null);
        }
#pragma warning disable CA1031 // The row already changed on the outbox; any receipt failure is reported beside that outcome, not as a failed write.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            _services
                .GetService<ILogger<MessagingCommands>>()
                ?.LogMessagingOutboxReceiptFailed(exception, id, store.Name);

            return (applied, _MaskedMessage(exception));
        }
    }

    private static DashboardRowResult _PublishedRow(string id, PublishedOperationResult result, string? receiptFailure)
    {
        var row =
            result.Outcome == InboxOperationOutcome.Applied ? _Done(id) : _Skipped(id, _OutcomeReason(result.Outcome));

        if (receiptFailure is null)
        {
            return row;
        }

        var note = $"The receipt was not recorded: {receiptFailure}";

        return row with
        {
            Reason = row.Reason is null ? note : $"{row.Reason}. {note}",
        };
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyToScheduledAsync(
        DashboardCommandRequest request,
        OperatorAuthorizationContext authorization,
        string id,
        Func<ScheduledRefusals, string?> rule,
        Func<
            IScheduledDeliveryOperationsApi,
            ScheduledDeliveryOperationRequest,
            CancellationToken,
            ValueTask<ScheduledDeliveryOperationResult>
        > writeAsync,
        bool keepsRow,
        CancellationToken cancellationToken
    )
    {
        var (found, scheduled, refusal) = await _ReadScheduledAsync(id, request.User, cancellationToken)
            .ConfigureAwait(false);
        refusal ??= rule(_ScheduledRules(scheduled!));

        if (refusal is not null)
        {
            return (_Skipped(id, refusal), true);
        }

        var store = found!.Value.Store;
        var operations = store.Storage.GetScheduledDeliveryOperationsApi();
        var write = new ScheduledDeliveryOperationRequest(
            Guid.CreateVersion7(),
            scheduled!.StorageId,
            scheduled.ExpectedDueAt,
            request.Reason,
            authorization
        );
        var result = await writeAsync(operations, write, cancellationToken).ConfigureAwait(false);

        if (result.Outcome != InboxOperationOutcome.Applied)
        {
            return (_Skipped(id, _OutcomeReason(result.Outcome)), true);
        }

        if (keepsRow)
        {
            _Publish(MessageType.Publish, scheduled.StorageId, scheduled.MessageId, store);
        }
        else
        {
            _PublishRemoved(MessageType.Publish, scheduled.StorageId, store);
        }

        return (_Done(id), false);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyToCircuitAsync(
        string id,
        Func<CircuitRefusals, string?> rule,
        Func<ICircuitBreakerMonitor, string, CancellationToken, ValueTask<bool>> changeAsync,
        string unchanged,
        CancellationToken cancellationToken
    )
    {
        var refusal = rule(_CircuitRefusals(id));

        if (refusal is not null || !MessagingViews.TryParseCircuitId(id, out _, out var key))
        {
            return (_Skipped(id, refusal ?? UnknownCircuit), true);
        }

        var monitor = _services.GetRequiredService<ICircuitBreakerMonitor>();
        var changed = await changeAsync(monitor, key, cancellationToken).ConfigureAwait(false);

        // The circuit moved between the rule check and the call, such as a half-open probe that closed it.
        return changed ? (_Done(id), false) : (_Skipped(id, unchanged), true);
    }

    private async Task<(DashboardRowResult Row, bool Refused)> _ApplyToNodeAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        if (_BackpressureRefusal(id) is { } refusal)
        {
            return (_Skipped(id, refusal), true);
        }

        await _services
            .GetRequiredService<IRetryProcessorMonitor>()
            .ResetBackpressureAsync(cancellationToken)
            .ConfigureAwait(false);

        return (_Done(id), false);
    }

    private async Task<ReceivedRefusals> _ReceivedRefusalsAsync(ObjectRef target, CancellationToken cancellationToken)
    {
        var (_, view, refusal) = await _ReadReceivedAsync(target.Id, cancellationToken).ConfigureAwait(false);

        return refusal is null ? _ReceivedRules(view!) : (refusal, refusal, refusal, refusal, refusal);
    }

    private async Task<(string? Resend, string? Delete, string? DispatchNow, string? Revoke)> _PublishedRefusalsAsync(
        ObjectRef target,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var (_, view, refusal) = await _ReadPublishedAsync(target.Id, cancellationToken).ConfigureAwait(false);

        if (refusal is not null)
        {
            return (refusal, refusal, refusal, refusal);
        }

        var (resend, delete) = _PublishedRules(view!);

        // Only a pending row can be a scheduled delivery, so a terminal row costs no scheduled read.
        if (_IsTerminal(view!))
        {
            return (resend, delete, NotScheduled, NotScheduled);
        }

        var (_, scheduled, scheduledRefusal) = await _ReadScheduledAsync(target.Id, user, cancellationToken)
            .ConfigureAwait(false);

        if (scheduledRefusal is not null)
        {
            return (resend, delete, scheduledRefusal, scheduledRefusal);
        }

        var (dispatchNow, revoke) = _ScheduledRules(scheduled!);

        return (resend, delete, dispatchNow, revoke);
    }

    private async Task<(Found? Found, MessageView? View, string? Refusal)> _ReadReceivedAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        var (found, refusal) = await _FindAsync(MessageType.Subscribe, id, cancellationToken).ConfigureAwait(false);

        if (refusal is not null)
        {
            return (null, null, refusal);
        }

        var view = await _ReadViewAsync(found!.Value, cancellationToken).ConfigureAwait(false);

        if (view is null)
        {
            return (null, null, Gone);
        }

        // The audited writes fence on the generation's incarnation; a store that records none cannot run them.
        return view.IncarnationId is null ? (null, null, NotSupportedByStore) : (found, view, null);
    }

    private async Task<(Found? Found, MessageView? View, string? Refusal)> _ReadPublishedAsync(
        string id,
        CancellationToken cancellationToken
    )
    {
        var (found, refusal) = await _FindAsync(MessageType.Publish, id, cancellationToken).ConfigureAwait(false);

        if (refusal is not null)
        {
            return (null, null, refusal);
        }

        // An outbox row's write runs on the outbox and its receipt on the main store; without both halves of that
        // seam no audited write can run, so the row is refused before it is read.
        if (!found!.Value.Store.HoldsReceived && !_CanWriteOutbox(found.Value.Store))
        {
            return (null, null, NotSupportedForOutboxes);
        }

        var view = await _ReadViewAsync(found.Value, cancellationToken).ConfigureAwait(false);

        return view is null ? (null, null, Gone) : (found, view, null);
    }

    private bool _CanWriteOutbox(MessagingStore store) =>
        store.Storage is IAdditionalOutboxOperations && _stores.Primary.Storage is IAdditionalOutboxOperations;

    private async Task<(Found? Found, ScheduledDeliveryView? View, string? Refusal)> _ReadScheduledAsync(
        string id,
        ClaimsPrincipal user,
        CancellationToken cancellationToken
    )
    {
        var (found, refusal) = await _FindAsync(MessageType.Publish, id, cancellationToken).ConfigureAwait(false);

        if (refusal is not null)
        {
            return (null, null, refusal);
        }

        var store = found!.Value.Store;

        if (!store.HoldsReceived)
        {
            return (null, null, NotSupportedForOutboxes);
        }

        IScheduledDeliveryOperationsApi operations;

        try
        {
            operations = store.Storage.GetScheduledDeliveryOperationsApi();
        }
        catch (NotSupportedException)
        {
            return (null, null, NotSupportedByStore);
        }

        // A read: it needs an authenticated principal, not a named operator.
        var page = await operations
            .QueryAsync(
                new ScheduledDeliveryQuery { StorageIds = [found.Value.Id.StorageId], PageSize = 1 },
                new OperatorAuthorizationContext(MessagingModuleApi.Reader(user)),
                cancellationToken
            )
            .ConfigureAwait(false);

        return page.Items.Count == 0 ? (null, null, NotScheduled) : (found, page.Items[0], null);
    }

    private async Task<(Found? Found, string? Refusal)> _FindAsync(
        MessageType type,
        string id,
        CancellationToken cancellationToken
    )
    {
        if (!MessagingObjectId.TryParse(id, out var objectId))
        {
            return (null, Gone);
        }

        if (!string.Equals(objectId.Node, _stores.NodeName, StringComparison.Ordinal))
        {
            return (null, OtherNode);
        }

        if (type == MessageType.Subscribe && _stores.Find(objectId.Store) is { HoldsReceived: false })
        {
            return (null, NotSupportedForOutboxes);
        }

        var found = await _sources.FindAsync(type, objectId, cancellationToken).ConfigureAwait(false);

        return found is { } row ? (new Found(type, row.Id, row.Store, row.Message), null) : (null, Gone);
    }

    private static Task<MessageView?> _ReadViewAsync(Found found, CancellationToken cancellationToken) =>
        MessagingViews.ReadViewAsync(
            found.Store,
            found.Type,
            found.Id.StorageId,
            MessagingViews.MessageIdOf(found.Message),
            cancellationToken
        );

    private CircuitRefusals _CircuitRefusals(string id)
    {
        if (_onKubernetes.Value)
        {
            return (OnePodOnly, OnePodOnly);
        }

        if (!MessagingViews.TryParseCircuitId(id, out var node, out var key))
        {
            return (UnknownCircuit, UnknownCircuit);
        }

        if (!string.Equals(node, _stores.NodeName, StringComparison.Ordinal))
        {
            return (OtherNode, OtherNode);
        }

        if (_services.GetService<ICircuitBreakerMonitor>()?.GetSnapshot(key) is not { } snapshot)
        {
            return (UnknownCircuit, UnknownCircuit);
        }

        return (
            snapshot.State == CircuitBreakerState.Closed ? AlreadyClosed : null,
            snapshot.State == CircuitBreakerState.Open ? AlreadyOpen : null
        );
    }

    private string? _BackpressureRefusal(string id)
    {
        if (_onKubernetes.Value)
        {
            return OnePodOnly;
        }

        if (!string.Equals(id, _stores.NodeName, StringComparison.Ordinal))
        {
            return OtherNode;
        }

        if (_services.GetService<IRetryProcessorMonitor>() is not { } monitor)
        {
            return NoRetryProcessor;
        }

        return monitor.IsBackedOff ? null : NotBackedOff;
    }

    private void _Publish(MessageType type, Guid storageId, string messageId, MessagingStore store)
    {
        _services.GetService<MessagingChangePublisher>()?.Enqueue(type, storageId, messageId, store);
    }

    private void _PublishRemoved(MessageType type, Guid storageId, MessagingStore store)
    {
        _services.GetService<MessagingChangePublisher>()?.PublishRemoved(type, storageId, store);
    }

    private DashboardRowResult _Failure(string id, Exception exception)
    {
        _services.GetService<ILogger<MessagingCommands>>()?.LogMessagingCommandFailed(exception, id);

        return _Failed(id, _MaskedMessage(exception));
    }

    // A storage failure's message reaches the operator's browser, so it is masked like a log entry's.
    private string _MaskedMessage(Exception exception)
    {
        var message = exception.Message;

        return _services.GetService<ILogTextMasker>()?.Mask(message) ?? message;
    }

    // A row is terminal once it succeeded, or failed with no retry left; only then may an operator act on it.
    private static bool _IsTerminal(MessageView view) =>
        view.StatusName is StatusName.Succeeded or StatusName.Failed && view.NextRetryAt is null;

    private static ReceivedRefusals _ReceivedRules(MessageView view)
    {
        // A row that parks a key can be a replay that lost its consumer: it never finishes, so only Discard ends it.
        var discard = view.HoldsParkedKey ? null : ParksNoKey;
        var purge = view.HoldsParkedKey ? KeyParked : null;

        if (!_IsTerminal(view))
        {
            var unfinished = view.HoldsParkedKey ? ReplayLostConsumer : StillProcessing;
            return (unfinished, discard, purge ?? unfinished, unfinished, view.IsHeld ? null : NotHeld);
        }

        return view.IsHeld
            ? (ReleaseFirst, discard, purge ?? HeldReleaseFirst, AlreadyHeld, null)
            : (null, discard, purge, null, NotHeld);
    }

    private static (string? Resend, string? Delete) _PublishedRules(MessageView view)
    {
        if (!_IsTerminal(view))
        {
            return (StillProcessing, StillProcessing);
        }

        return (view.StatusName == StatusName.Failed ? null : NotFailed, null);
    }

    private static ScheduledRefusals _ScheduledRules(ScheduledDeliveryView view)
    {
        // A delivery attempt already ran inline, so the row is a retry in progress, not a waiting delivery.
        if (view.InlineAttempts > 0)
        {
            return (StillProcessing, StillProcessing);
        }

        // Revoking a leased row is safe: the dispatcher re-checks the row before it sends. Dispatching it again is not.
        return (view.IsLeased ? Leased : null, null);
    }

    private static (MessageType Type, MessageOperationKind Kind) _OperationKind(string commandId) =>
        _Handlers.TryGetValue(commandId, out var handler) && handler.Operation is { } operation
            ? operation
            : throw new ArgumentException($"Command '{commandId}' does not run over a filter.", nameof(commandId));

    private static CommandHandler _Received(
        Func<ReceivedRefusals, string?> rule,
        Func<IInboxOperationsApi, InboxOperationRequest, CancellationToken, ValueTask<InboxOperationResult>> writeAsync,
        bool keepsRow,
        (MessageType Type, MessageOperationKind Kind)? operation = null
    ) =>
        new(
            NeedsOperator: true,
            (self, request, authorization, id, token) =>
                self._ApplyToReceivedAsync(request, authorization!, id, rule, writeAsync, keepsRow, token),
            operation
        );

    private static CommandHandler _Scheduled(
        Func<ScheduledRefusals, string?> rule,
        Func<
            IScheduledDeliveryOperationsApi,
            ScheduledDeliveryOperationRequest,
            CancellationToken,
            ValueTask<ScheduledDeliveryOperationResult>
        > writeAsync,
        bool keepsRow
    ) =>
        new(NeedsOperator: true, (self, request, authorization, id, token) =>
            self._ApplyToScheduledAsync(request, authorization!, id, rule, writeAsync, keepsRow, token)
        );

    private static CommandHandler _Circuit(
        Func<CircuitRefusals, string?> rule,
        Func<ICircuitBreakerMonitor, string, CancellationToken, ValueTask<bool>> changeAsync,
        string unchanged
    ) =>
        new(NeedsOperator: false, (self, _, _, id, token) =>
            self._ApplyToCircuitAsync(id, rule, changeAsync, unchanged, token)
        );

    /// <summary>
    /// Refuses an Operation filter before anything is counted, sampled, sent to another node, or changed, when it has a
    /// field the command's rows do not take, or when it searches message content for a user without the payload
    /// permission: the scope's count and sample would tell the user whether a value appears in any stored message. A
    /// filter that does not parse is left to the parse's own refusal.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// The command takes no filter, the filter has a field the command's rows do not take, or it searches content and
    /// the user may not read payloads.
    /// </exception>
    internal static void ThrowWhenFilterRefused(string commandId, JsonElement filter, bool canReadPayload)
    {
        MessagingListScope? scope;

        try
        {
            scope = filter.Deserialize(MessagingDashboardJsonContext.Default.MessagingListScope);
        }
        catch (JsonException)
        {
            return;
        }

        if (scope is not null)
        {
            _ThrowOnRefusedFields(_OperationKind(commandId).Type, scope);
            _ThrowWhenSearchingContent(scope, canReadPayload);
        }
    }

    // Ignoring a field would put every row the filter's other fields match in scope.
    private static void _ThrowOnRefusedFields(MessageType type, MessagingListScope filter)
    {
        CommandRules.ThrowOnUnknownFilterFields(filter.UnknownFields);

        // The filter of a published failure group carries an empty consumer, which is no selection.
        if (type == MessageType.Publish && !string.IsNullOrEmpty(filter.Consumer))
        {
            throw new ArgumentException(
                "Published messages have no consumer, so their filter does not take 'consumer'.",
                nameof(filter)
            );
        }
    }

    private static void _ThrowWhenSearchingContent(MessagingListScope filter, bool canReadPayload)
    {
        if (!canReadPayload && !string.IsNullOrEmpty(filter.Content))
        {
            throw new ArgumentException(ContentOperationNeedsPayload, nameof(filter));
        }
    }

    private (MessagingStore Store, MessagingListScope Filter) _ParseFilter(MessageType type, JsonElement filter)
    {
        MessagingListScope scope;

        try
        {
            scope = filter.Deserialize(MessagingDashboardJsonContext.Default.MessagingListScope)
                ?? new MessagingListScope();
        }
        catch (JsonException exception)
        {
            throw new ArgumentException("The filter is not a Messaging list filter.", nameof(filter), exception);
        }

        _ThrowOnRefusedFields(type, scope);

        // A filter for another node's rows is sent to that node; one that reaches this node unrouted must not run
        // over this node's rows instead.
        if (!string.IsNullOrEmpty(scope.Node) && !string.Equals(scope.Node, _stores.NodeName, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"The filter selects the rows of node '{scope.Node}', not this node's.",
                nameof(filter)
            );
        }

        // The list refuses such a range, so a filter carrying one did not come from a list the operator saw.
        if (scope is { From: { } from, Before: { } before } && before <= from)
        {
            throw new ArgumentException("The filter's 'before' is not later than its 'from'.", nameof(filter));
        }

        // The list's search refuses longer text, so a filter carrying it did not come from a list the operator saw. The
        // refusal names the field, never the text: a refused confirm is answered and may be logged.
        if (scope.Content is { Length: > MessagingSearchRequestValidator.MaxContentLength })
        {
            throw new ArgumentException(
                $"The filter's 'content' takes at most {MessagingSearchRequestValidator.MaxContentLength} characters.",
                nameof(filter)
            );
        }

        if (scope.CorrelationId is { Length: > MessagingSearchRequestValidator.MaxCorrelationIdLength })
        {
            throw new ArgumentException(
                $"The filter's 'correlationId' takes at most {MessagingSearchRequestValidator.MaxCorrelationIdLength} "
                    + "characters.",
                nameof(filter)
            );
        }

        if (scope.Status is { } status && !Enum.IsDefined(status))
        {
            throw new ArgumentException($"The filter names an unknown status '{status}'.", nameof(filter));
        }

        // A lane the list does not take, such as one stored by a newer host, would scope rows no list shows.
        if (scope.Lane is { } lane && lane is not (MessageLane.Bus or MessageLane.Queue))
        {
            throw new ArgumentException($"The filter names an unknown lane '{lane}'.", nameof(filter));
        }

        var store = (string.IsNullOrEmpty(scope.Store) ? _stores.Primary : _stores.Find(scope.Store))
            ?? throw new ArgumentException($"The filter names an unknown store '{scope.Store}'.", nameof(filter));

        // Received rows live in the main store only, so a received-row Operation over an additional outbox has nothing
        // to change. A published-row Operation runs over the outbox and records its receipts in the main store, so both
        // stores must support the outbox write seam.
        if (!store.HoldsReceived && (type == MessageType.Subscribe || !_CanWriteOutbox(store)))
        {
            throw new ArgumentException(
                $"Store '{store.Name}' is an additional outbox; {NotSupportedForOutboxes.ToLowerInvariant()}.",
                nameof(filter)
            );
        }

        return (store, scope);
    }

    // A store without the API is the caller's choice of store, not a failure, so the callers answer it as a refusal.
    private static bool _TryGetOperationsApi(
        MessagingStore store,
        MessageType type,
        out IInboxOperationsApi? inbox,
        out IPublishedOperationsApi? published
    )
    {
        inbox = null;
        published = null;

        try
        {
            if (type == MessageType.Subscribe)
            {
                inbox = store.Storage.GetInboxOperationsApi();
            }
            else
            {
                published = store.Storage.GetPublishedOperationsApi();
            }

            return true;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The search's time limit over the caller's token; <see langword="null"/> when the filter searches nothing.</summary>
    private CancellationTokenSource? _SearchDeadline(MessagingListScope filter, CancellationToken cancellationToken)
    {
        if (!filter.IsSearch)
        {
            return null;
        }

        var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(_searchTimeout);

        return deadline;
    }

    /// <summary>
    /// Whether <paramref name="exception"/> is the search running out of its time rather than the request ending. A
    /// provider reports a cancelled command its own way (SqlClient as a <c>SqlException</c>), so the deadline, not the
    /// exception's type, decides.
    /// </summary>
    private static bool _IsSearchTimeout(
        Exception exception,
        CancellationTokenSource? deadline,
        CancellationToken cancellationToken
    ) =>
        exception is not ArgumentException
        && deadline is { IsCancellationRequested: true }
        && !cancellationToken.IsCancellationRequested;

    /// <summary>
    /// The filter the operator log records: the parsed filter, with the searched text replaced by a marker, so neither
    /// the text nor a property that only looks unlike it reaches the log. <see langword="null"/> when nothing was
    /// searched, so the log records the filter as sent.
    /// </summary>
    private static JsonElement? _LoggedFilter(MessagingListScope filter)
    {
        if (!filter.IsSearch)
        {
            return null;
        }

        var redacted = filter with
        {
            Content = string.IsNullOrEmpty(filter.Content) ? null : RedactedSearch,
            CorrelationId = string.IsNullOrEmpty(filter.CorrelationId) ? null : RedactedSearch,
        };

        return JsonSerializer.SerializeToElement(redacted, MessagingDashboardJsonContext.Default.MessagingListScope);
    }

    private static MessageOperationScope _Scope(
        MessageType type,
        MessageOperationKind kind,
        MessagingListScope filter,
        DateTimeOffset highWater
    )
    {
        var query = filter.ToQuery(type);

        return new MessageOperationScope
        {
            Kind = kind,
            // A held row is refused by Re-execute, so the scope leaves it out instead of counting a row it will skip.
            Query = kind == MessageOperationKind.ReExecute ? query with { IsHeld = false } : query,
            HighWaterMark = highWater,
        };
    }

    private static ValueTask<MessageOperationChunk> _ReadScopeAsync(
        IInboxOperationsApi? inbox,
        IPublishedOperationsApi? published,
        MessageType type,
        MessageOperationScope scope,
        Guid? after,
        int size,
        CancellationToken cancellationToken
    ) =>
        type == MessageType.Subscribe
            ? inbox!.ReadOperationScopeAsync(scope, after, size, cancellationToken)
            : published!.ReadOperationScopeAsync(scope, after, size, cancellationToken);

    private static DateTimeOffset _ParseMark(string mark)
    {
        if (
            long.TryParse(mark, NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks <= DateTimeOffset.MaxValue.UtcTicks
        )
        {
            return new DateTimeOffset(ticks, TimeSpan.Zero);
        }

        throw new ArgumentException($"'{mark}' is not a Messaging Operation mark.", nameof(mark));
    }

    private static string _NotSupportedReason(MessagingStore store) =>
        store.HoldsReceived ? NotSupportedByStore : NotSupportedForOutboxes;

    private string _NotSupportedReason(string id) =>
        MessagingObjectId.TryParse(id, out var objectId) && _stores.Find(objectId.Store) is { HoldsReceived: false }
            ? NotSupportedForOutboxes
            : NotSupportedByStore;

    private string _RowId(MessagingStore store, Guid storageId) =>
        new MessagingObjectId(_stores.NodeName, store.Name, storageId).ToString();

    private static string _OutcomeReason(InboxOperationOutcome outcome) =>
        outcome switch
        {
            InboxOperationOutcome.NotFound => Gone,
            InboxOperationOutcome.Active => StillProcessing,
            InboxOperationOutcome.Held => HeldReleaseFirst,
            InboxOperationOutcome.KeyParked => KeyParked,
            InboxOperationOutcome.OperationConflict => OperationIdUsed,
            _ => Changed,
        };

    private static DashboardRowResult _Done(string id) => new() { Id = id, Outcome = DashboardRowOutcome.Done };

    private static DashboardRowResult _Skipped(string id, string reason) =>
        new()
        {
            Id = id,
            Outcome = DashboardRowOutcome.Skipped,
            Reason = reason,
        };

    private static DashboardRowResult _Failed(string id, string reason) =>
        new()
        {
            Id = id,
            Outcome = DashboardRowOutcome.Failed,
            Reason = reason,
        };

    private static DashboardCommandAvailability _Answer(ObjectRef target, string commandId, string? refusal) =>
        new()
        {
            Target = target,
            CommandId = commandId,
            Allowed = refusal is null,
            DisabledReason = refusal,
        };

    /// <summary>
    /// One command's apply path. A row command runs only for a named operator, whom its store write records; a
    /// circuit or back-pressure command acts on this node's memory. <see cref="Operation"/> is set for a command that
    /// also runs over a filter.
    /// </summary>
    private sealed record CommandHandler(
        bool NeedsOperator,
        Func<
            MessagingCommands,
            DashboardCommandRequest,
            OperatorAuthorizationContext?,
            string,
            CancellationToken,
            Task<(DashboardRowResult Row, bool Refused)>
        > ApplyAsync,
        (MessageType Type, MessageOperationKind Kind)? Operation = null
    );

    private readonly record struct Found(
        MessageType Type,
        MessagingObjectId Id,
        MessagingStore Store,
        MediumMessage Message
    );
}

internal static partial class MessagingCommandsLogs
{
    [LoggerMessage(
        EventId = 2140,
        EventName = "MessagingDashboardCommandFailed",
        Level = LogLevel.Warning,
        Message = "Messaging dashboard command failed on row {RowId}; the row is reported failed."
    )]
    internal static partial void LogMessagingCommandFailed(this ILogger logger, Exception exception, string rowId);

    [LoggerMessage(
        EventId = 2141,
        EventName = "MessagingDashboardOutboxReceiptFailed",
        Level = LogLevel.Warning,
        Message = "Messaging dashboard changed row {RowId} on outbox {Outbox} but did not record its receipt in the main store."
    )]
    internal static partial void LogMessagingOutboxReceiptFailed(
        this ILogger logger,
        Exception exception,
        string rowId,
        string outbox
    );
}
