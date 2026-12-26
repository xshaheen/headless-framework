// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Says that the current flow handles a message inside the transactional inbox of a raw-connection messaging storage,
/// so a command on a <c>DbContext</c> refuses to commit apart from the inbox record instead of doing it silently.
/// </summary>
/// <remarks>
/// It carries no unit, so a unit of work still travels only through its handle. A <c>DbContext</c> opens
/// its own connection, and a pooled one cannot see the service scope of the attempt, so the signal follows the flow.
/// The scope closes for every flow that inherited it, so work the consumer started and left running is not refused once
/// the attempt ended. Reading the signal allocates nothing.
/// </remarks>
internal static class RawInboxAttempt
{
    internal const string RefusalMessage =
        "A DbContext cannot commit inside the transactional inbox of a raw-connection messaging storage: its writes "
        + "would commit apart from the inbox record, and a redelivered message would write them again. "
        + "To commit both in one transaction, store messages with UsePostgreSqlEntityFramework<TContext>() or "
        + "UseSqlServerEntityFramework<TContext>(), or write through the transaction of "
        + "ConsumeContext.GetRequiredUnitOfWork(). "
        + "To let them commit apart, set EnableTransactionalInbox = false on PostgreSqlMessagingOptions or "
        + "SqlServerMessagingOptions, and MessagingOptions.MinimumInboxGuarantee = InboxGuarantee.Durable.";

    private static readonly AmbientValue<bool> _Running = new();

    /// <summary>Whether the current flow is inside a raw inbox attempt and outside an exempt store save.</summary>
    public static bool IsRunning => _Running.Current;

    /// <summary>Marks the current flow as inside a raw inbox attempt until the returned handle is disposed.</summary>
    [MustDisposeResource]
    public static IDisposable Enter() => _Running.Push(value: true);

    /// <summary>
    /// Lets a built-in store that commits alone by contract save inside a raw inbox attempt, until the returned handle is
    /// disposed. Returns <see langword="null" /> outside an attempt, where nothing is refused.
    /// </summary>
    [MustDisposeResource]
    public static IDisposable? ExemptStoreSave() => _Running.Current ? _Running.Push(value: false) : null;

    /// <summary>Refuses a command that would commit apart from the inbox record.</summary>
    /// <exception cref="InvalidOperationException">The current flow is inside a raw inbox attempt.</exception>
    public static void ThrowIfRunning()
    {
        if (_Running.Current)
        {
            throw new InvalidOperationException(RefusalMessage);
        }
    }
}
