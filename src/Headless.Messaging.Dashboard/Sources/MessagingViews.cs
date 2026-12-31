// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Messaging.Internal;

namespace Headless.Messaging.Dashboard;

/// <summary>
/// The object kinds the Messaging module shows, their ids, and how stored rows read as the shell's objects and changes.
/// </summary>
/// <remarks>
/// An object id is <c>{node}~{store}~{storage id}</c>: the node that serves the row, written by its configured
/// <see cref="MessagingDashboardOptions.NodeName"/>, the store that holds it (<c>primary</c> for the main store, else
/// the outbox's name), and the row's storage id. The stores are shared by every node, so a change has no
/// <see cref="ObjectRef.Node"/> and is sent on the topics <c>messaging.published</c> and <c>messaging.received</c>.
/// A circuit's change is sent on <c>messaging.circuit</c> by the node that holds the circuit.
/// </remarks>
internal static class MessagingViews
{
    /// <summary>A published (outbox) row; its stream topic is <c>messaging.published</c>.</summary>
    public const string PublishedKind = "published";

    /// <summary>A received (inbox) row; its stream topic is <c>messaging.received</c>.</summary>
    public const string ReceivedKind = "received";

    /// <summary>A consumer identity, from the host manifest.</summary>
    public const string ConsumerKind = "consumer";

    /// <summary>
    /// One node's circuit breaker for one consumer, with the id <c>{node}~{circuit key}</c>. A circuit lives in a node's
    /// memory, so its id names the node and its commands act on that node alone. Its stream topic is
    /// <c>messaging.circuit</c>.
    /// </summary>
    public const string CircuitKind = "circuit";

    /// <summary>A node serving the module, with its node name as the id; its retry back-pressure lives in its memory.</summary>
    public const string NodeKind = "node";

    /// <summary>A consumer's object id: <c>{node}~{consumer}</c>. A node name never holds a <c>~</c>.</summary>
    public static string ConsumerId(string node, string consumer) =>
        node + MessagingObjectId.Separator.ToString() + consumer;

    public static string CircuitId(string node, string circuitKey) =>
        node + MessagingObjectId.Separator.ToString() + circuitKey;

    /// <summary>
    /// Splits a circuit id at its first separator: a node name never holds one, and the circuit key may.
    /// </summary>
    public static bool TryParseCircuitId(string? id, out string node, out string circuitKey)
    {
        var separator = id?.IndexOf(MessagingObjectId.Separator, StringComparison.Ordinal) ?? -1;

        if (separator <= 0 || separator == id!.Length - 1)
        {
            node = string.Empty;
            circuitKey = string.Empty;

            return false;
        }

        node = id[..separator];
        circuitKey = id[(separator + 1)..];

        return true;
    }

    /// <summary>
    /// Reads a circuit key, <c>{lane number}:{consumer identity}</c>, apart: a circuit belongs to one consumer on
    /// one lane. A key in another shape is the consumer whole, with no lane.
    /// </summary>
    public static (string Consumer, MessageLane? Lane) ReadCircuitKey(string circuitKey)
    {
        var separator = circuitKey.IndexOf(':', StringComparison.Ordinal);

        return
            separator > 0
            && separator < circuitKey.Length - 1
            && short.TryParse(
                circuitKey.AsSpan(0, separator),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out var lane
            )
            && Enum.IsDefined((MessageLane)lane)
            ? (circuitKey[(separator + 1)..], (MessageLane)lane)
            : (circuitKey, null);
    }

    /// <summary>A circuit as the circuits view lists it and as its change's projection carries it.</summary>
    public static MessagingCircuitView CircuitView(
        string node,
        string circuitKey,
        CircuitBreakerSnapshot snapshot,
        string? version
    )
    {
        var (consumer, lane) = ReadCircuitKey(circuitKey);

        return new MessagingCircuitView(
            CircuitId(node, circuitKey),
            consumer,
            lane,
            snapshot.State,
            snapshot.ConsecutiveFailures,
            snapshot.FailureThreshold,
            snapshot.OpenedAt,
            snapshot.EstimatedRemainingOpenDuration,
            version
        );
    }

    /// <summary>
    /// A circuit's change: its row, or no projection for a circuit the node no longer tracks, so views read the list
    /// again. Every field is written, nulls included, because a patch must clear what a closed circuit no longer has.
    /// </summary>
    public static DashboardChange CircuitChange(
        string node,
        string circuitKey,
        CircuitBreakerSnapshot? snapshot,
        string version
    ) =>
        new()
        {
            Target = Ref(CircuitKind, CircuitId(node, circuitKey)),
            Version = version,
            Projection = snapshot is null
                ? null
                : JsonSerializer.SerializeToElement(
                    CircuitView(node, circuitKey, snapshot, version),
                    MessagingCircuitChangeJsonContext.Default.MessagingCircuitView
                ),
        };

    public static string KindOf(MessageType type) => type == MessageType.Publish ? PublishedKind : ReceivedKind;

    public static string KindOf(Persistence.MessageChangeKind kind) =>
        kind == Persistence.MessageChangeKind.Published ? PublishedKind : ReceivedKind;

    public static bool TryParseKind(string? kind, out MessageType type)
    {
        type = string.Equals(kind, ReceivedKind, StringComparison.Ordinal)
            ? MessageType.Subscribe
            : MessageType.Publish;

        return string.Equals(kind, PublishedKind, StringComparison.Ordinal)
            || string.Equals(kind, ReceivedKind, StringComparison.Ordinal);
    }

    public static ObjectRef Ref(string kind, string id) =>
        new()
        {
            Module = MessagingDashboardOptions.ModuleId,
            Kind = kind,
            Id = id,
        };

    public static ObjectRef Ref(MessageType type, MessagingObjectId id) => Ref(KindOf(type), id.ToString());

    /// <summary>The version a change of a row carries: its change marker in UTC ticks, fixed-width for the shell.</summary>
    public static string VersionOf(DateTimeOffset changedAt) => VersionOf(changedAt.UtcTicks);

    /// <summary>A version from UTC ticks, fixed-width for the shell.</summary>
    public static string VersionOf(long utcTicks) => utcTicks.ToString("D19", CultureInfo.InvariantCulture);

    public static DashboardObject ToObject(MessageType type, MessagingObjectId id, MediumMessage message) =>
        new()
        {
            Target = Ref(type, id),
            Title = MessageNameOf(message) ?? "(unnamed)",
            Status = message.StatusName?.ToString(),
            TraceId = _TraceIdOf(message),
        };

    public static DashboardChange Change(
        MessageType type,
        MessagingObjectId id,
        MessagingRowView row,
        string version,
        bool affectsAttention
    ) =>
        new()
        {
            Target = Ref(type, id),
            Version = version,
            Projection = JsonSerializer.SerializeToElement(row, MessagingDashboardJsonContext.Default.MessagingRowView),
            AffectsAttention = affectsAttention,
        };

    /// <summary>
    /// The version a purge or delete publishes its row's removal at: above any marker, so no earlier change of the row
    /// follows it.
    /// </summary>
    public static readonly string RemovedVersion = VersionOf(long.MaxValue);

    /// <summary>A change that makes views refetch a row that is gone, so they show it no longer exists.</summary>
    public static DashboardChange Removed(MessageType type, MessagingObjectId id, string version) =>
        new()
        {
            Target = Ref(type, id),
            Version = version,
            Projection = null,
            AffectsAttention = true,
        };

    /// <summary>
    /// Whether a row in <paramref name="status"/> can enter or leave a Needs-you group: a failure, or a success that
    /// can follow one.
    /// </summary>
    public static bool AffectsAttention(StatusName? status) => status is StatusName.Failed or StatusName.Succeeded;

    /// <summary>The most characters of a failure a list row carries; the message's detail serves the whole text.</summary>
    public const int MaxReasonLength = 240;

    /// <summary>
    /// The line of a stored failure that names its cause, <c>Type: message</c>, for a list row, cut at
    /// <see cref="MaxReasonLength"/>. Returns <see langword="null"/> for a row that is not failed, whose stored text
    /// may be an earlier attempt's.
    /// </summary>
    /// <remarks>
    /// The stored text is each exception of the chain as its <c>Type: message</c> line over its frames. A consumer's
    /// failure is stored inside <see cref="SubscriberExecutionFailedException"/>, which repeats the message and hides
    /// the type an operator tells causes apart by, so the line after it that names an exception is the reason; the
    /// wrapper's own line stands only when no such line follows. Blank lines, stack frames, and the <c>###</c> frame
    /// an aggregate is written in never name a failure.
    /// </remarks>
    public static string? ReasonOf(StatusName? status, string? exceptionInfo)
    {
        if (status != StatusName.Failed || string.IsNullOrWhiteSpace(exceptionInfo))
        {
            return null;
        }

        string? wrapper = null;

        foreach (var line in exceptionInfo.AsSpan().EnumerateLines())
        {
            var text = line.Trim();

            if (
                text.IsEmpty
                || text.StartsWith("###", StringComparison.Ordinal)
                || text.StartsWith("at ", StringComparison.Ordinal)
                || text.StartsWith("---", StringComparison.Ordinal)
            )
            {
                continue;
            }

            if (wrapper is null)
            {
                if (!text.StartsWith(_WrapperPrefix, StringComparison.Ordinal))
                {
                    return _Cut(text);
                }

                wrapper = _Cut(text);

                continue;
            }

            // A later line of the wrapper's own message names no exception; the wrapped one opens with its type.
            var colon = text.IndexOf(": ", StringComparison.Ordinal);

            if (colon > 0 && !text[..colon].Contains(' '))
            {
                return _Cut(text);
            }
        }

        return wrapper;
    }

    private const string _WrapperPrefix = nameof(SubscriberExecutionFailedException) + ":";

    private static string _Cut(ReadOnlySpan<char> text) =>
        text.Length > MaxReasonLength ? text[..MaxReasonLength].ToString() : text.ToString();

    internal static string? MessageNameOf(MediumMessage message) =>
        message.Origin.Headers.TryGetValue(Headers.MessageName, out var name) ? name : null;

    internal static string? MessageIdOf(MediumMessage message) =>
        message.Origin.Headers.TryGetValue(Headers.MessageId, out var id) ? id : null;

    /// <summary>
    /// Reads one stored row's list projection, including its consumer, hold, and change marker.
    /// </summary>
    /// <remarks>
    /// Narrow a custom provider's list by logical message id when it is available. Follow the continuation
    /// until the exact storage id is found or the list is exhausted.
    /// </remarks>
    public static async Task<MessageView?> ReadViewAsync(
        MessagingStore store,
        MessageType type,
        Guid storageId,
        string? messageId,
        CancellationToken cancellationToken
    )
    {
        var monitoring = store.Monitoring;
        if (monitoring is IStorageIdMonitoringApi exact)
        {
            var rows = await exact.GetMessageViewsAsync(type, [storageId], cancellationToken).ConfigureAwait(false);

            return rows.Count > 0 ? rows[0].View : null;
        }

        var query = new MessageListQuery { MessageType = type, MessageId = messageId };
        MessageListPosition? after = null;

        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await monitoring
                .ListMessagesAsync(query, after, _ViewPageSize, cancellationToken)
                .ConfigureAwait(false);
            var row = page.Items.FirstOrDefault(row => row.StorageId == storageId);
            if (row is not null)
            {
                return row;
            }

            after = page.Next;
        } while (after is not null);

        return null;
    }

    /// <summary>
    /// Reads one stored row's list projection together with its stored failure text, returning <see langword="null"/>
    /// when the row is not found.
    /// </summary>
    public static async Task<(MessageView View, string? ExceptionInfo)?> ReadViewWithExceptionAsync(
        MessagingStore store,
        MessageType type,
        Guid storageId,
        string? messageId,
        CancellationToken cancellationToken
    )
    {
        var monitoring = store.Monitoring;

        if (monitoring is IStorageIdMonitoringApi exact)
        {
            var rows = await exact.GetMessageViewsAsync(type, [storageId], cancellationToken).ConfigureAwait(false);

            return rows.Count > 0 ? (rows[0].View, rows[0].ExceptionInfo) : null;
        }

        var view = await ReadViewAsync(store, type, storageId, messageId, cancellationToken).ConfigureAwait(false);

        if (view is null)
        {
            return null;
        }

        string? exceptionInfo = null;

        if (view.StatusName == StatusName.Failed)
        {
            var details =
                type == MessageType.Publish
                    ? await monitoring.GetPublishedMessagesAsync([storageId], cancellationToken).ConfigureAwait(false)
                    : await monitoring.GetReceivedMessagesAsync([storageId], cancellationToken).ConfigureAwait(false);
            exceptionInfo = details.FirstOrDefault(row => row.StorageId == storageId)?.ExceptionInfo;
        }

        return (view, exceptionInfo);
    }

    private const int _ViewPageSize = 100;

    private static string? _TraceIdOf(MediumMessage message)
    {
        // A W3C traceparent is version-traceid-parentid-flags; the trace id is the second field.
        if (!message.Origin.Headers.TryGetValue(Headers.TraceParent, out var traceParent) || traceParent is null)
        {
            return null;
        }

        var parts = traceParent.Split('-');

        return parts.Length == 4 && parts[1].Length == 32 ? parts[1] : null;
    }
}

/// <summary>
/// The id of one Messaging object: <c>{node}~{store}~{storage id}</c>, with the main store written as
/// <c>primary</c>.
/// </summary>
/// <param name="Node">The node that serves the row.</param>
/// <param name="Store">The store that holds the row.</param>
/// <param name="StorageId">The row's storage id.</param>
internal readonly record struct MessagingObjectId(string Node, string Store, Guid StorageId)
{
    public const char Separator = '~';

    public override string ToString() => $"{Node}{Separator}{Store}{Separator}{StorageId:D}";

    public static bool TryParse(string? value, out MessagingObjectId id)
    {
        id = default;
        var parts = value?.Split(Separator);

        if (
            parts is not { Length: 3 }
            || parts[0].Length == 0
            || parts[1].Length == 0
            || !Guid.TryParse(parts[2], out var storageId)
        )
        {
            return false;
        }

        id = new MessagingObjectId(parts[0], parts[1], storageId);

        return true;
    }
}

/// <summary>The slim projection of one row that a list row patches itself with, and the row of every list.</summary>
internal sealed record MessagingRowView
{
    public required string Id { get; init; }

    public required string Store { get; init; }

    public required Guid StorageId { get; init; }

    public string? MessageId { get; init; }

    public string? Name { get; init; }

    public MessageLane Lane { get; init; }

    public StatusName? Status { get; init; }

    public string? Consumer { get; init; }

    public int Retries { get; init; }

    public DateTimeOffset Added { get; init; }

    public DateTimeOffset? ExpiresAt { get; init; }

    public DateTimeOffset? NextRetryAt { get; init; }

    public DateTimeOffset? ChangedAt { get; init; }

    public string? FailureFingerprint { get; init; }

    /// <summary>The named transport that sends a published row; <see langword="null"/> for the default one.</summary>
    public string? Transport { get; init; }

    public string? TenantId { get; init; }

    /// <summary>
    /// What a failed row failed with, as <see cref="MessagingViews.ReasonOf"/> reads it; <see langword="null"/> for a
    /// row that is not failed, and for a read that did not fetch the stored failure.
    /// </summary>
    public string? Reason { get; init; }

    /// <summary>Whether a received row is held; <see langword="null"/> when the read did not say.</summary>
    public bool? IsHeld { get; init; }

    /// <summary>
    /// Whether a received row parks its key until an operator re-executes or discards it; <see langword="null"/> when
    /// the read did not say.
    /// </summary>
    public bool? ParksKey { get; init; }

    /// <summary>
    /// The inbox generation a received row is, set only by the generations read, and <see langword="null"/> there for
    /// a row the store keeps no generation for.
    /// </summary>
    public MessagingGenerationView? Generation { get; init; }

    /// <summary>Whether the row failed for good: <see cref="StatusName.Failed"/> with no retry pending.</summary>
    public bool Terminal => Status == StatusName.Failed && NextRetryAt is null;

    public static MessagingRowView From(MessagingObjectId id, MessageView view, string? exceptionInfo = null) =>
        new()
        {
            Id = id.ToString(),
            Store = id.Store,
            StorageId = view.StorageId,
            MessageId = view.MessageId,
            Name = view.Name,
            Lane = view.Lane,
            Status = view.StatusName,
            Consumer = view.ConsumerIdentity,
            Retries = view.Retries,
            Added = view.Added,
            ExpiresAt = view.ExpiresAt,
            NextRetryAt = view.NextRetryAt,
            ChangedAt = view.ChangedAt,
            FailureFingerprint = view.FailureFingerprint,
            Transport = view.TransportName,
            TenantId = view.TenantId,
            Reason = MessagingViews.ReasonOf(view.StatusName, exceptionInfo),
            IsHeld = view.IsHeld,
            ParksKey = view.HoldsParkedKey,
        };

    public static MessagingRowView From(
        MessagingObjectId id,
        MessageType type,
        MediumMessage message,
        StatusName? status = null,
        DateTimeOffset? changedAt = null
    ) =>
        new()
        {
            Id = id.ToString(),
            Store = id.Store,
            StorageId = message.StorageId,
            MessageId = MessagingViews.MessageIdOf(message),
            Name = MessagingViews.MessageNameOf(message),
            Lane = message.Lane,
            Status = message.StatusName ?? status,
            Consumer =
                type == MessageType.Subscribe
                    ? message.InboxKey?.ConsumerIdentity ?? message.Origin.GetConsumerIdentity()
                    : null,
            Retries = message.Retries,
            Added = message.Added,
            ExpiresAt = message.ExpiresAt,
            NextRetryAt = message.NextRetryAt,
            ChangedAt = changedAt,
            FailureFingerprint = message.FailureFingerprint,
            Transport = message.TransportName,
            TenantId = message.InboxKey?.TenantId,
            Reason = MessagingViews.ReasonOf(message.StatusName ?? status, message.ExceptionInfo),
        };
}

/// <summary>
/// One row with everything its detail page shows: headers, content, the failure, the correlation id, and the culture.
/// For a user without the payload permission the headers and content are withheld and <see cref="PayloadWithheld"/> is
/// set.
/// </summary>
internal sealed record MessagingMessageDetail(
    MessagingRowView Row,
    IReadOnlyDictionary<string, string?> Headers,
    string Content,
    string? ExceptionInfo
)
{
    /// <summary>
    /// The correlation id from the stored headers. It is served apart from them, because a user who may not read the
    /// headers may still search by it and open its trace.
    /// </summary>
    // A peer's answer read back without headers leaves them null, so the read is guarded.
    public string? CorrelationId { get; init; } = Headers?.GetValueOrDefault(Messaging.Headers.CorrelationId);

    /// <summary>
    /// The validated, normalized formatting culture from the stored headers. It is served apart from them, because a
    /// user who may not read the headers may still inspect a recognized culture tag without exposing raw header text.
    /// </summary>
    public string? Culture { get; init; } = _ValidatedCulture(Headers?.GetValueOrDefault(Messaging.Headers.Culture));

    /// <summary>
    /// The validated, normalized UI culture from the stored headers. It is served apart from them, because a user who
    /// may not read the headers may still inspect a recognized UI culture tag without exposing raw header text.
    /// </summary>
    public string? UICulture { get; init; } =
        _ValidatedCulture(Headers?.GetValueOrDefault(Messaging.Headers.UICulture));

    /// <summary>
    /// The claim-check reference of a message whose body is held in the claim check, or <see langword="null"/> for a
    /// message carried inline. It is served apart from the headers, because a user who may not read the body may still
    /// see where it is and how large it is.
    /// </summary>
    public MessagingClaimCheckView? ClaimCheck { get; init; } = MessagingClaimCheckView.From(Headers);

    /// <summary>Whether the headers and content were withheld from a user without the payload permission.</summary>
    public bool PayloadWithheld { get; init; }

    /// <summary>
    /// Returns this detail with its headers and content withheld, keeping the row, the failure, the correlation id,
    /// and any validated culture tags.
    /// </summary>
    public MessagingMessageDetail Withheld() =>
        this with
        {
            Headers = new Dictionary<string, string?>(StringComparer.Ordinal),
            Content = string.Empty,
            // Read back from a peer's JSON, an absent correlation id or culture arrives as null rather than the
            // headers' value, and a peer on an older build sends it only inside the headers. Re-validate both sources
            // so arbitrary untrusted header text is never exposed when payloads are withheld.
            CorrelationId = CorrelationId ?? Headers?.GetValueOrDefault(Messaging.Headers.CorrelationId),
            Culture = _ValidatedCulture(Culture)
                ?? _ValidatedCulture(Headers?.GetValueOrDefault(Messaging.Headers.Culture)),
            UICulture = _ValidatedCulture(UICulture)
                ?? _ValidatedCulture(Headers?.GetValueOrDefault(Messaging.Headers.UICulture)),
            // A peer on an older build sends the reference only inside the headers.
            ClaimCheck = ClaimCheck ?? MessagingClaimCheckView.From(Headers),
            PayloadWithheld = true,
        };

    private static string? _ValidatedCulture(string? value) =>
        value is { Length: > 0 and <= MessageOptions.CultureMaxLength }
        && CultureHelper.TryGetCultureInfo(value, out var culture)
            ? culture.Name
            : null;
}

/// <summary>Where a claimed message's body is held and how many bytes it is, read from its header with no I/O.</summary>
/// <param name="Location">The location the claim check returned for the body.</param>
/// <param name="Length">The body's length in bytes.</param>
internal sealed record MessagingClaimCheckView(string Location, long Length)
{
    /// <summary>Reads the reference from <paramref name="headers"/>, or <see langword="null"/> when there is none.</summary>
    public static MessagingClaimCheckView? From(IReadOnlyDictionary<string, string?>? headers) =>
        _FromHeader(headers?.GetValueOrDefault(Messaging.Headers.ClaimCheck));

    /// <inheritdoc cref="From(IReadOnlyDictionary{string, string?}?)"/>
    public static MessagingClaimCheckView? From(IDictionary<string, string?> headers) =>
        _FromHeader(headers.TryGetValue(Messaging.Headers.ClaimCheck, out var header) ? header : null);

    private static MessagingClaimCheckView? _FromHeader(string? header) =>
        ClaimCheckReference.TryParse(header, out var reference)
            ? new MessagingClaimCheckView(reference.Location, reference.Length)
            : null;
}

/// <summary>Whether a claimed message's body is still in the claim check.</summary>
/// <param name="State">
/// <see cref="Exists"/>, <see cref="Missing"/>, or <see cref="Unknown"/> when the check failed, ran out of time, or this
/// node has no claim check.
/// </param>
internal sealed record MessagingClaimCheckState(string State)
{
    public const string Exists = "exists";
    public const string Missing = "missing";
    public const string Unknown = "unknown";
}

/// <summary>
/// One page of a list over one table of one or more stores: the rows, the stores' summed capped count, and the stores
/// that did not answer. Only the first page, the one read without a cursor, carries the count; a later page leaves it
/// out, so the list keeps the first page's.
/// </summary>
/// <remarks>
/// <see cref="Incomplete"/> is set when a search ran out of time in a store: that store's rows and count are missing,
/// so the page and the count say only what the other stores found, never that the store matched nothing. Its rows
/// come on a later page, as an unavailable store's do.
/// </remarks>
internal sealed record MessagingRowList(
    IReadOnlyList<MessagingRowView> Items,
    int? Count,
    bool? CountCapped,
    string? NextCursor,
    IReadOnlyList<string> Unavailable,
    bool Incomplete = false
);

/// <summary>
/// The generations of one received message: its rows across consumers and re-executions, oldest first, each with its
/// <see cref="MessagingRowView.Generation"/>.
/// </summary>
internal sealed record MessagingGenerationList(IReadOnlyList<MessagingRowView> Items);

/// <summary>What the inbox records about one generation of a received message.</summary>
/// <param name="Number">The generation number: <c>0</c> for the first delivery, one more for each re-execution.</param>
/// <param name="IncarnationId">The generation's incarnation, which its audited operations fence on.</param>
/// <param name="Origin"><c>original</c> for a delivered generation, <c>replay</c> for one an operator re-executed.</param>
/// <param name="IsCurrent">Whether this is the message's current generation for its consumer.</param>
/// <param name="ReplayOfIncarnationId">The incarnation a replay re-executed; null for an original.</param>
/// <param name="ReplayOfId">
/// The object id of the row a replay re-executed, when the store still keeps it; null otherwise.
/// </param>
/// <param name="ExpiresAt">When retention may delete the ended generation; null while it has not ended.</param>
/// <param name="Recovery">
/// <c>orphaned</c> when no host had the consumer registered, so the generation waits for its registration to return
/// and recovery probes it; else <c>routable</c>.
/// </param>
internal sealed record MessagingGenerationView(
    long Number,
    Guid IncarnationId,
    string Origin,
    bool IsCurrent,
    Guid? ReplayOfIncarnationId,
    string? ReplayOfId,
    DateTimeOffset? ExpiresAt,
    string Recovery
)
{
    public static MessagingGenerationView From(InboxGenerationView generation, string? replayOfId) =>
        new(
            generation.Generation,
            generation.IncarnationId,
            generation.ReplayParentIncarnationId is null ? "original" : "replay",
            generation.IsCurrentGeneration,
            generation.ReplayParentIncarnationId,
            replayOfId,
            generation.EffectiveExpiresAt,
            generation.IsOrphaned ? "orphaned" : "routable"
        );
}

/// <summary>The pending scheduled deliveries of one store, or why the store cannot list them.</summary>
internal sealed record MessagingScheduledList(
    string Store,
    bool Supported,
    IReadOnlyList<ScheduledDeliveryView> Items,
    long TotalCount,
    string? Reason
);

/// <summary>
/// One page of the keys a message parks, the longest parked first, or why the store cannot list them.
/// </summary>
internal sealed record MessagingParkedKeyList(
    string Store,
    bool Supported,
    IReadOnlyList<MessagingParkedKeyRow> Items,
    long TotalCount,
    string? Reason
);

/// <summary>One parked key, named by the message that parks it.</summary>
/// <param name="Id">The object id of the message that parks the key, which Re-execute and Discard act on.</param>
/// <param name="Status">
/// <see cref="StatusName.Failed"/>, unless the row is a replay that lost its consumer, which only Discard ends.
/// </param>
/// <param name="FailedAt">When the message failed for good; <see langword="null"/> for an unfinished replay.</param>
/// <param name="ParkedMessages">How many later messages of the key wait behind it.</param>
internal sealed record MessagingParkedKeyRow(
    string Id,
    string MessageId,
    string Name,
    string Consumer,
    MessageLane Lane,
    StatusName Status,
    string? TenantId,
    DateTimeOffset? FailedAt,
    long ParkedMessages
)
{
    public static MessagingParkedKeyRow From(MessagingObjectId id, ParkedKeyView view) =>
        new(
            id.ToString(),
            view.MessageId,
            view.MessageName,
            view.ConsumerIdentity,
            view.Lane,
            view.Status,
            view.TenantId,
            view.FailedAt,
            view.ParkedMessages
        );
}

/// <summary>One page of the operator ledger, newest first, and the cursor of the next page.</summary>
internal sealed record MessagingReceiptList(IReadOnlyList<MessagingOperationReceiptView> Items, string? NextCursor);

/// <summary>One consumer's circuit breaker on one lane, as the circuits view lists it.</summary>
/// <param name="Id">The circuit's object id, <c>{node}~{circuit key}</c>, which its commands act on.</param>
/// <param name="Consumer">The consumer identity, as the consumers read names it, without the key's lane.</param>
/// <param name="Lane">The lane the circuit guards; null for a key that names none.</param>
/// <param name="Version">
/// The version of the circuit's latest change, so a list row and a stream change of the circuit compare; null on a
/// host that publishes no circuit changes.
/// </param>
internal sealed record MessagingCircuitView(
    string Id,
    string Consumer,
    MessageLane? Lane,
    CircuitBreakerState State,
    int ConsecutiveFailures,
    int FailureThreshold,
    DateTimeOffset? OpenedAt,
    TimeSpan? EstimatedRemainingOpenDuration,
    string? Version
);

internal sealed record MessagingCircuitList(IReadOnlyList<MessagingCircuitView> Items);

/// <summary>
/// The stored work each store still holds waiting, as <see cref="IMonitoringApi.GetBacklogAsync"/> counts it.
/// </summary>
/// <param name="AsOf">When this node read the stores.</param>
/// <param name="Stores">Every store that answered, in its configured order.</param>
/// <param name="Unavailable">The stores that failed or did not answer in time; none of them reads as an empty backlog.</param>
internal sealed record MessagingBacklog(
    DateTimeOffset AsOf,
    IReadOnlyList<MessagingStoreBacklog> Stores,
    IReadOnlyList<string> Unavailable
);

/// <summary>One store's backlog.</summary>
/// <param name="PublishedPending">The published rows still waiting to reach the broker.</param>
/// <param name="OldestPublishedSeconds">How long the oldest of them has waited; null when none is pending.</param>
/// <param name="ReceivedPending">
/// The received rows still waiting to be handled; null for an additional outbox, which holds none.
/// </param>
/// <param name="OldestReceivedSeconds">How long the oldest of them has waited; null when none is pending.</param>
internal sealed record MessagingStoreBacklog(
    string Store,
    long PublishedPending,
    double? OldestPublishedSeconds,
    long? ReceivedPending,
    double? OldestReceivedSeconds
);

/// <summary>A node serving the module: this node, or one discovery lists.</summary>
/// <param name="Stores">The stores the node reads; empty for another node, which names its own.</param>
/// <param name="State">
/// What the last forwarded call to another node found, such as <c>not-answering</c>, or null before the first call
/// and for this node.
/// </param>
/// <param name="Instances">
/// Each discovered instance of another node, with its address, port, and tags; null for this node, which discovery
/// does not list.
/// </param>
internal sealed record MessagingNodeView(
    string Name,
    bool IsLocal,
    IReadOnlyList<string> Stores,
    string? State = null,
    IReadOnlyList<DiscoveredPeerInstance>? Instances = null
);

internal sealed record MessagingNodeList(IReadOnlyList<MessagingNodeView> Items)
{
    /// <summary>Gets what the last discovery read found, or null when forwarding is off.</summary>
    public string? Discovery { get; init; }
}

/// <summary>
/// The last five minutes of this node's throughput, one entry per second. A second the node did not measure, such
/// as one before its listener started, is <see langword="null"/>, never zero.
/// </summary>
internal sealed record MessagingRealtimeMetrics(
    IReadOnlyList<long> Seconds,
    IReadOnlyList<int?> PublishedPerSecond,
    IReadOnlyList<int?> ConsumedPerSecond,
    IReadOnlyList<int?> ConsumeElapsedMs
);

/// <summary>
/// The last 24 hours of each store's finished rows, per UTC hour: one series per status, its entries in the order of
/// <see cref="HourStarts"/>. A row counts in the hour it was added, under its status now.
/// </summary>
/// <param name="AsOf">When this node read the stores.</param>
/// <param name="HourStarts">The start of each hour, oldest first; the last is the current, still running hour.</param>
/// <param name="Stores">
/// Every store this node reads, in its configured order. A store that did not answer has null series and is named in
/// <paramref name="Unavailable"/>; it is never shown as zero.
/// </param>
/// <param name="Unavailable">The stores that failed or did not answer in time.</param>
internal sealed record MessagingHourlyHistory(
    DateTimeOffset AsOf,
    IReadOnlyList<DateTimeOffset> HourStarts,
    IReadOnlyList<MessagingHourlyStore> Stores,
    IReadOnlyList<string> Unavailable
)
{
    /// <summary>How many hours the history covers.</summary>
    public const int Hours = 24;

    /// <summary>Gets the width of one bucket, as an ISO 8601 duration.</summary>
    public string Interval { get; init; } = "PT1H";

    /// <summary>Gets the zone the buckets are cut in.</summary>
    public string Zone { get; init; } = "UTC";
}

/// <summary>One store's hourly series.</summary>
/// <param name="Published">The store's published rows; null when the store did not answer.</param>
/// <param name="Received">
/// The store's received rows; null when the store did not answer, and for an additional outbox, which holds none.
/// </param>
internal sealed record MessagingHourlyStore(
    string Store,
    MessagingHourlySeries? Published,
    MessagingHourlySeries? Received
);

/// <summary>
/// Succeeded and failed counts per hour. An entry is null for an hour the store did not count, never zero.
/// </summary>
internal sealed record MessagingHourlySeries(IReadOnlyList<int?> Succeeded, IReadOnlyList<int?> Failed);

/// <summary>The filter a received or published list sends, and a Needs-you group hands over.</summary>
internal sealed record MessagingListScope
{
    /// <summary>The node whose rows the filter selects; <see langword="null"/> for the node that runs it.</summary>
    public string? Node { get; init; }

    public string? Store { get; init; }

    public StatusName? Status { get; init; }

    public bool TerminalOnly { get; init; }

    public string? Consumer { get; init; }

    public string? Name { get; init; }

    public string? Fingerprint { get; init; }

    public MessageLane? Lane { get; init; }

    public string? MessageId { get; init; }

    /// <summary>The inclusive lower bound of the added time.</summary>
    public DateTimeOffset? From { get; init; }

    /// <summary>The exclusive upper bound of the added time.</summary>
    public DateTimeOffset? Before { get; init; }

    /// <summary>
    /// The text the stored content must contain, as the list's content search sent it. It reaches the server only in
    /// a POST body and the Operation's encrypted token, never a URL or a log.
    /// </summary>
    public string? Content { get; init; }

    /// <summary>The correlation id every row must carry, as the list's correlation search sent it.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The fields of the filter that name no property. An Operation refuses a filter that has any.</summary>
    [JsonExtensionData]
    public IDictionary<string, JsonElement>? UnknownFields { get; set; }

    /// <summary>Gets a value indicating whether the filter carries a content or correlation id search.</summary>
    [JsonIgnore]
    public bool IsSearch => !string.IsNullOrEmpty(Content) || !string.IsNullOrEmpty(CorrelationId);

    public MessageListQuery ToQuery(MessageType type) =>
        new()
        {
            MessageType = type,
            Status = Status,
            TerminalOnly = TerminalOnly,
            ConsumerIdentity = string.IsNullOrEmpty(Consumer) ? null : Consumer,
            Name = string.IsNullOrEmpty(Name) ? null : Name,
            FailureFingerprint = string.IsNullOrEmpty(Fingerprint) ? null : Fingerprint,
            Lane = Lane,
            MessageId = string.IsNullOrEmpty(MessageId) ? null : MessageId,
            AddedFrom = From,
            AddedBefore = Before,
            Content = string.IsNullOrEmpty(Content) ? null : Content,
            CorrelationId = string.IsNullOrEmpty(CorrelationId) ? null : CorrelationId,
        };
}

[JsonSourceGenerationOptions(
    JsonSerializerDefaults.Web,
    UseStringEnumConverter = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
)]
[JsonSerializable(typeof(MessagingRowView))]
[JsonSerializable(typeof(MessagingMessageDetail))]
[JsonSerializable(typeof(MessagingClaimCheckState))]
[JsonSerializable(typeof(MessagingRowList))]
[JsonSerializable(typeof(MessagingGenerationList))]
[JsonSerializable(typeof(MessagingScheduledList))]
[JsonSerializable(typeof(MessagingParkedKeyList))]
[JsonSerializable(typeof(MessagingReceiptList))]
[JsonSerializable(typeof(MessagingCircuitList))]
[JsonSerializable(typeof(MessagingSequentialState))]
[JsonSerializable(typeof(MessagingBacklog))]
[JsonSerializable(typeof(MessagingNodeList))]
[JsonSerializable(typeof(MessagingRealtimeMetrics))]
[JsonSerializable(typeof(MessagingHourlyHistory))]
[JsonSerializable(typeof(MessagingPingResult))]
[JsonSerializable(typeof(MessagingPingRequest))]
[JsonSerializable(typeof(MessagingListScope))]
[JsonSerializable(typeof(MessagingSearchRequest))]
[JsonSerializable(typeof(object))]
[JsonSerializable(typeof(JsonElement))]
internal sealed partial class MessagingDashboardJsonContext : JsonSerializerContext;

/// <summary>Writes a circuit's projection with its nulls, which <see cref="MessagingDashboardJsonContext"/> omits.</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web, UseStringEnumConverter = true)]
[JsonSerializable(typeof(MessagingCircuitView))]
internal sealed partial class MessagingCircuitChangeJsonContext : JsonSerializerContext;
