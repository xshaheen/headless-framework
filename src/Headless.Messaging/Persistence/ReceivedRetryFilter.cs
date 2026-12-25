// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging.Persistence;

/// <summary>Which due received rows a host may claim for retry.</summary>
/// <remarks>
/// <para>
/// A row with an inbox record belongs to a registered consumer. A host claims it unless <see cref="LimitsInboxRows"/>
/// asks it to leave the rows of other identities alone.
/// </para>
/// <para>
/// A row without one usually belongs to a runtime subscription, which exists only on the hosts that attached it. A host
/// claims it when it runs the row's identity. A row of any other identity waits, unclaimed and unchanged, for a host that
/// does, until it has been due for longer than <see cref="MissingSubscriptionTimeout"/>. After that every host may claim
/// it, so that one of them ends it.
/// </para>
/// </remarks>
[PublicAPI]
public sealed record ReceivedRetryFilter
{
    /// <summary>
    /// The competing consumer identities the calling host runs now, compared ordinally. An empty set runs none.
    /// </summary>
    public required IReadOnlyCollection<string> ConsumerIdentities
    {
        get;
        init => field = Argument.IsNotNull(value);
    }

    /// <summary>
    /// Whether <see cref="ConsumerIdentities"/> limits rows with an inbox record too, as on a host started with
    /// <c>ConsumeOnly</c>. When <see langword="false"/>, the host claims such a row whatever its identity.
    /// </summary>
    public required bool LimitsInboxRows { get; init; }

    /// <summary>
    /// How long a row without an inbox record may stay due, on the store's clock, before a host that does not run its
    /// identity may claim it.
    /// </summary>
    public required TimeSpan MissingSubscriptionTimeout
    {
        get;
        init => field = Argument.IsPositive(value);
    }
}
