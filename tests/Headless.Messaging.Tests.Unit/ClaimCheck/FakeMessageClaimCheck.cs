// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using Headless.Messaging;

namespace Tests.ClaimCheck;

/// <summary>
/// An in-memory claim check that records each store and can lose, alter, or fail a body on cue, so a test shows what
/// the pipeline does when the store misbehaves.
/// </summary>
public sealed class FakeMessageClaimCheck : IMessageClaimCheck
{
    private readonly ConcurrentDictionary<string, byte[]> _bodies = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<MessageClaimStoreContext> _stores = new();
    private int _nextLocation;
    private int _reads;

    /// <summary>
    /// Changes each body as it is stored: return different bytes to alter it, or <see langword="null"/> to lose it.
    /// </summary>
    public Func<byte[], byte[]?> Tamper { get; set; } = static body => body;

    /// <summary>Fails a read with the exception it returns, given the read's number from one; reads succeed by default.</summary>
    public Func<int, Exception?> ReadFault { get; set; } = static _ => null;

    /// <summary>Gets the context of every store, oldest first.</summary>
    public IReadOnlyList<MessageClaimStoreContext> Stores => [.. _stores];

    /// <summary>Gets every body the store holds, by location.</summary>
    public IReadOnlyDictionary<string, byte[]> Bodies => _bodies;

    /// <summary>Gets how many reads ran.</summary>
    public int Reads => Volatile.Read(ref _reads);

    public ValueTask<string> StoreAsync(
        MessageClaimStoreContext context,
        ReadOnlyMemory<byte> body,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var location = string.Create(
            CultureInfo.InvariantCulture,
            $"fake/{context.MessageName}/{Interlocked.Increment(ref _nextLocation)}"
        );
        _stores.Enqueue(context);

        if (Tamper(body.ToArray()) is { } stored)
        {
            _bodies[location] = stored;
        }

        return ValueTask.FromResult(location);
    }

    public ValueTask<byte[]?> ReadAsync(string messageName, string location, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (ReadFault(Interlocked.Increment(ref _reads)) is { } fault)
        {
            throw fault;
        }

        return ValueTask.FromResult(_bodies.GetValueOrDefault(location));
    }

    public ValueTask<bool> ExistsAsync(string messageName, string location, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_bodies.ContainsKey(location));
    }
}

/// <summary>A lane config that opts a route into the claim check, as the claim-check package's own config does.</summary>
public sealed record TestClaimCheckLane(int ThresholdBytes) : Headless.Messaging.Transport.IMessageClaimCheckContract;
