// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Storage.InMemory;

internal sealed class MemoryMessage : MediumMessage
{
    private static long _lastSequenceNo;

    public required string Name { get; init; }

    public string ConsumerIdentity { get; init; } = null!;

    // Shares the base property's storage, so a row the monitoring API returns as a MediumMessage carries its status.
    public new StatusName StatusName
    {
        get => base.StatusName ?? default;
        set => base.StatusName = value;
    }

    public bool IsCurrentGeneration { get; set; } = true;

    public Guid? LifecycleId { get; set; }

    public Guid? ReplayParentIncarnationId { get; set; }

    public Guid? ReplayOperationId { get; set; }

    public DateTimeOffset? TerminalAt { get; set; }

    public DateTimeOffset? EffectiveExpiresAt { get; set; }

    public bool IsHeld { get; set; }

    public DateTimeOffset? HeldAt { get; set; }

    public string? HeldBy { get; set; }

    public string? HoldReason { get; set; }

    public Guid? HoldOperationId { get; set; }

    /// <summary>
    /// The row's change marker: moved forward by every write that changes the row's visible state, never by a lease or
    /// lock write. Written only through the storage's stamp.
    /// </summary>
    public DateTimeOffset ChangedAt { get; set; }

    public TimeSpan InboxRetention { get; set; } = TimeSpan.FromDays(30);

    /// <summary>
    /// The row's admission order, the in-memory counterpart of the SQL providers' identity column. A process-wide
    /// counter keeps it increasing across every store in the process, which is all the order a sequential consumer
    /// compares within one store needs.
    /// </summary>
    public long SequenceNo { get; } = Interlocked.Increment(ref _lastSequenceNo);

    /// <summary>The place in its key's order a replayed row took over from the row it replays.</summary>
    public long? SequencePosition { get; init; }

    /// <summary>Where the row stands in its key's order.</summary>
    public long SequencePlace => SequencePosition ?? SequenceNo;

    /// <summary>Whether the row failed for good and kept its key, which parks the later rows of the key.</summary>
    public bool HoldsParkedKey =>
        ParksKey && SequenceKey is not null && StatusName is StatusName.Failed && NextRetryAt is null;

    /// <summary>
    /// Whether removing the row would release its key silently: it holds the key, or it is the unfinished replay of a
    /// row that did.
    /// </summary>
    public bool GuardsParkedKey =>
        HoldsParkedKey || (ParksKey && SequenceKey is not null && SequencePosition is not null);

    /// <summary>
    /// Whether the row's parked key needs an operator: the row holds the key, or it is a replay that lost its consumer
    /// and will not finish on its own.
    /// </summary>
    public bool NeedsKeyResolution => HoldsParkedKey || (GuardsParkedKey && IsInboxOrphaned);
}
