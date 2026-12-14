// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Stores message bodies that exceed their contract's claim-check threshold outside the message, and reads them back.
/// </summary>
/// <remarks>
/// <para>
/// The core calls it; an implementation only moves bytes. On publish, the core serializes the message, and when the body
/// is longer than the threshold its lane declared (<see cref="Transport.IMessageClaimCheckContract"/>) it calls
/// <see cref="StoreAsync"/> before the outbox row is written. The core then sends and stores a fixed placeholder body
/// with the <see cref="Headers.ClaimCheck"/> header, which carries the returned location, the byte length, and the
/// SHA-256 the core computed. On consume, the core calls <see cref="ReadAsync"/> when it executes the message and checks
/// the length and hash itself, so an implementation does not repeat that check.
/// </para>
/// <para>
/// Register at most one implementation. A contract lane that declares a threshold on a host with no implementation
/// fails at startup.
/// </para>
/// <para>
/// <b>Evolution policy:</b> implementations live in provider packages. A new capability arrives as another interface
/// an implementation can also implement; existing members never gain parameters.
/// </para>
/// </remarks>
public interface IMessageClaimCheck
{
    /// <summary>Stores a claimed body and returns where it was stored.</summary>
    /// <param name="context">The message the body belongs to.</param>
    /// <param name="body">The serialized body, exactly as the core hashed it.</param>
    /// <param name="cancellationToken">Cancels the store.</param>
    /// <returns>
    /// The opaque location the core writes into the claim-check header and later passes to <see cref="ReadAsync"/>. It
    /// must not contain control characters.
    /// </returns>
    /// <exception cref="InvalidOperationException">The body cannot be claimed, for example because it would be deleted
    /// before the message can still be replayed. The publish fails before any row is stored.</exception>
    ValueTask<string> StoreAsync(
        MessageClaimStoreContext context,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken
    );

    /// <summary>Reads a claimed body back.</summary>
    /// <param name="messageName">The name of the message whose header carries <paramref name="location"/>.</param>
    /// <param name="location">The location <see cref="StoreAsync"/> returned.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The stored bytes, or <see langword="null"/> when nothing is stored at <paramref name="location"/>.</returns>
    /// <exception cref="MessageClaimCheckException"><paramref name="location"/> does not belong to a message named
    /// <paramref name="messageName"/>; the message ends without a retry.</exception>
    /// <exception cref="MessageClaimCheckUnavailableException"><paramref name="location"/> points at a store this host
    /// is not configured to read; the consumer's failure policy decides whether to retry.</exception>
    ValueTask<byte[]?> ReadAsync(string messageName, string location, CancellationToken cancellationToken);

    /// <summary>Returns whether a claimed body is still stored, without reading it.</summary>
    /// <param name="messageName">The name of the message whose header carries <paramref name="location"/>.</param>
    /// <param name="location">The location <see cref="StoreAsync"/> returned.</param>
    /// <param name="cancellationToken">Cancels the check.</param>
    /// <returns><see langword="true"/> when a body is stored at <paramref name="location"/>.</returns>
    /// <exception cref="MessageClaimCheckException"><paramref name="location"/> does not belong to a message named
    /// <paramref name="messageName"/>.</exception>
    /// <exception cref="MessageClaimCheckUnavailableException"><paramref name="location"/> points at a store this host
    /// is not configured to read.</exception>
    ValueTask<bool> ExistsAsync(string messageName, string location, CancellationToken cancellationToken);
}
