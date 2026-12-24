// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Redis;

namespace Tests;

/// <summary>
/// The consumer-name lease keys of one Redis server, as SET NX and the compare-and-act scripts treat them. Attaching it
/// to several stream-manager substitutes makes them stand in for processes that share that server.
/// </summary>
internal sealed class InMemoryConsumerNameLeases
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, string> _held = [with(StringComparer.Ordinal)];

    public int Renewals { get; private set; }

    /// <summary>Released once per renewal, after it settled, so a test can wait for each one.</summary>
    public SemaphoreSlim RenewalsSettled { get; } = new(0);

    public Func<Exception?> RenewFault { get; set; } = static () => null;

    public IReadOnlyCollection<string> HeldKeys
    {
        get
        {
            lock (_lock)
            {
                return [.. _held.Keys];
            }
        }
    }

    public IRedisStreamManager Attach(IRedisStreamManager streams)
    {
        streams
            .TryLeaseConsumerNameAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                lock (_lock)
                {
                    return Task.FromResult(_held.TryAdd(call.ArgAt<string>(0), call.ArgAt<string>(1)));
                }
            });
        streams
            .RenewConsumerNameLeaseAsync(
                Arg.Any<string>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(call =>
            {
                Task<bool> renewal;
                lock (_lock)
                {
                    Renewals++;
                    renewal = RenewFault() is { } fault
                        ? Task.FromException<bool>(fault)
                        : Task.FromResult(
                            _held.TryGetValue(call.ArgAt<string>(0), out var token)
                                && string.Equals(token, call.ArgAt<string>(1), StringComparison.Ordinal)
                        );
                }

                RenewalsSettled.Release();
                return renewal;
            });
        streams
            .ReleaseConsumerNameLeaseAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lock (_lock)
                {
                    var key = call.ArgAt<string>(0);
                    if (
                        _held.TryGetValue(key, out var token)
                        && string.Equals(token, call.ArgAt<string>(1), StringComparison.Ordinal)
                    )
                    {
                        _held.Remove(key);
                    }

                    return Task.CompletedTask;
                }
            });

        return streams;
    }

    public IRedisStreamManager Streams() => Attach(Substitute.For<IRedisStreamManager>());

    /// <summary>Hands <paramref name="key"/> to another client, as when the lease expired and someone took it.</summary>
    public void GiveToAnotherClient(string key)
    {
        lock (_lock)
        {
            _held[key] = "another-client";
        }
    }
}
