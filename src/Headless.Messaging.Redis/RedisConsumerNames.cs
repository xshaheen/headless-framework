// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Headless.Messaging.Redis;

/// <summary>
/// Hands out the consumer names a process reads a consumer group under: <c>{group}:{host}:{slot}</c>, with the lowest
/// slot no live client holds, in this process or any other. The host part is the framework's host name
/// (<c>IHostIdentityAccessor.HostName</c>), which can contain <c>/</c> (<c>namespace/pod</c>); Redis treats a consumer
/// name as an opaque string and nothing parses it back.
/// </summary>
/// <remarks>
/// A name must outlive the process for the startup read of the consumer's own pending entries to find anything: a
/// process restarted under the same host name takes the lowest free slot again, so it reads under the name it used
/// before and resumes the entries it left pending at once, instead of waiting for another consumer to claim them. A
/// name must also belong to one live client at a time, or a client that starts reads the pending entries another
/// client is still handling, and two processes that report the same host name (two copies on one machine, or
/// containers with a fixed hostname) would hand each other their in-flight entries. So each live name is a Redis key
/// that holds a token only its client knows: set if absent, renewed while the client runs, and deleted when it shuts
/// down. A crashed client's key expires after <see cref="LeaseTime"/>. A process restarted before then takes the next
/// slot, and the claim pass recovers the crashed client's entries after <c>PendingClaimMinIdleTime</c>.
/// </remarks>
internal sealed class RedisConsumerNames(
    string hostName,
    string hostPrefix,
    IRedisStreamManager redis,
    ILogger logger,
    TimeProvider? timeProvider = null
)
{
    // Long enough that a missed renewal or a short Redis outage keeps the name, short enough that a crashed process's
    // names are free again by the time an orchestrator has usually restarted it.
    internal static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(30);

    // Three renewals per lease, so two in a row can fail before the name is lost.
    internal static readonly TimeSpan RenewEvery = TimeSpan.FromSeconds(10);

    // Each live client holds one slot, so no group needs this many. Reaching it means every lease is refused, and an
    // error that names the cause beats probing forever.
    internal const int MaxSlots = 1024;

    // The renewal cadence has to match the server's TTL, which runs on real time, so it never follows an app clock.
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    /// <summary>Leases the lowest free consumer name of <paramref name="consumerGroup"/> and starts renewing it.</summary>
    /// <exception cref="InvalidOperationException">Every slot up to <see cref="MaxSlots"/> is held.</exception>
    public async Task<RedisConsumerNameLease> AcquireAsync(
        MessageLane lane,
        string consumerGroup,
        CancellationToken cancellationToken = default
    )
    {
        // Unique per lease, so a renewal or release can never act on a key another client took after this one lost it.
        var token = Guid.NewGuid().ToString("N");

        for (var slot = 0; slot < MaxSlots; slot++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{consumerGroup}:{hostName}:{slot}");
            var key = RedisPhysicalAddress.ConsumerNameLease(hostPrefix, lane, name);

            if (await redis.TryLeaseConsumerNameAsync(key, token, LeaseTime, cancellationToken).ConfigureAwait(false))
            {
                return RedisConsumerNameLease.Start(name, key, token, redis, logger, _timeProvider);
            }
        }

        throw new InvalidOperationException(
            $"Every Redis consumer name of group '{consumerGroup}' on host '{hostName}' up to slot {MaxSlots - 1} is held by a live client."
        );
    }
}

/// <summary>
/// A consumer name a client holds until it shuts down. A leased name is renewed in the background, and
/// <see cref="Lost"/> is cancelled when a renewal finds the key expired or held by another client: from then on another
/// client may read under the name, so the holder must stop reading. Disposing releases the name and is idempotent.
/// </summary>
internal sealed class RedisConsumerNameLease : IAsyncDisposable
{
    private readonly string? _key;
    private readonly string? _token;
    private readonly IRedisStreamManager? _redis;
    private readonly ILogger? _logger;
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _stopRenewing = new();
    private Task _renewing = Task.CompletedTask;
    private int _released;

    private RedisConsumerNameLease(
        string name,
        string? key = null,
        string? token = null,
        IRedisStreamManager? redis = null,
        ILogger? logger = null
    )
    {
        Name = name;
        Lost = _lost.Token;
        _key = key;
        _token = token;
        _redis = redis;
        _logger = logger;
    }

    public string Name { get; }

    /// <summary>Cancelled once the name may belong to another client; never cancelled for an unleased name.</summary>
    public CancellationToken Lost { get; }

    /// <summary>Gets whether Redis holds a lease on the name, which disposal gives back with a call to the server.</summary>
    public bool IsLeased => _redis is not null;

    /// <summary>
    /// A name held without a Redis lease, for a client built outside a factory, which nothing else in the process
    /// competes with.
    /// </summary>
    public static RedisConsumerNameLease Unleased(string name) => new(name);

    internal static RedisConsumerNameLease Start(
        string name,
        string key,
        string token,
        IRedisStreamManager redis,
        ILogger logger,
        TimeProvider timeProvider
    )
    {
        var lease = new RedisConsumerNameLease(name, key, token, redis, logger);
        lease._renewing = lease._RenewAsync(timeProvider);

        return lease;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _released, 1) != 0)
        {
            return;
        }

        await _stopRenewing.CancelAsync().ConfigureAwait(false);
        await _renewing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        if (_redis is not null)
        {
            try
            {
                await _redis.ReleaseConsumerNameLeaseAsync(_key!, _token!).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Shutdown must not fail on it: the key expires after LeaseTime, so a restart within that window only
                // reads under the next slot and leaves this one's pending entries to the claim pass.
                _logger!.RedisConsumerNameReleaseFailed(ex, Name);
            }
        }

        _stopRenewing.Dispose();
        _lost.Dispose();
    }

    private async Task _RenewAsync(TimeProvider timeProvider)
    {
        using var timer = new PeriodicTimer(RedisConsumerNames.RenewEvery, timeProvider);
        var lastConfirmedAt = timeProvider.GetTimestamp();

        try
        {
            while (await timer.WaitForNextTickAsync(_stopRenewing.Token).ConfigureAwait(false))
            {
                var renewalStartedAt = timeProvider.GetTimestamp();
                var remaining =
                    RedisConsumerNames.LeaseTime - timeProvider.GetElapsedTime(lastConfirmedAt, renewalStartedAt);

                // Once LeaseTime has elapsed since the last confirmed renewal, the key has expired on Redis and
                // another process may acquire the same slot immediately; declare the lease lost locally without
                // starting an unbounded Redis renewal call.
                if (remaining <= TimeSpan.Zero)
                {
                    _logger!.RedisConsumerNameLost(Name);
                    await _lost.CancelAsync().ConfigureAwait(false);
                    return;
                }

                bool held;
                Task<bool>? renewTask = null;
                try
                {
                    renewTask = _redis!.RenewConsumerNameLeaseAsync(
                        _key!,
                        _token!,
                        RedisConsumerNames.LeaseTime,
                        _stopRenewing.Token
                    );

                    held = await renewTask
                        .WaitAsync(remaining, timeProvider, _stopRenewing.Token)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (!_stopRenewing.IsCancellationRequested)
                {
                    if (renewTask is not null && !renewTask.IsCompleted)
                    {
                        _ObserveFault(renewTask);
                    }

                    if (timeProvider.GetElapsedTime(lastConfirmedAt) >= RedisConsumerNames.LeaseTime)
                    {
                        _logger!.RedisConsumerNameLost(Name);
                        await _lost.CancelAsync().ConfigureAwait(false);
                        return;
                    }

                    _logger!.RedisConsumerNameRenewFailed(ex, Name);
                    continue;
                }

                if (!held)
                {
                    _logger!.RedisConsumerNameLost(Name);
                    await _lost.CancelAsync().ConfigureAwait(false);
                    return;
                }

                lastConfirmedAt = renewalStartedAt;
            }
        }
        catch (OperationCanceledException) when (_stopRenewing.IsCancellationRequested)
        {
            // Released.
        }
    }

    private static void _ObserveFault(Task task)
    {
        _ = task.ContinueWith(
            static completed => _ = completed.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default
        );
    }
}

internal static partial class RedisConsumerNameLog
{
    [LoggerMessage(
        EventId = 3020,
        EventName = "RedisConsumerNameRenewFailed",
        Level = LogLevel.Warning,
        Message = "Renewing the lease on Redis consumer name {ConsumerName} failed; the name stays held until the lease expires"
    )]
    internal static partial void RedisConsumerNameRenewFailed(
        this ILogger logger,
        Exception exception,
        string consumerName
    );

    [LoggerMessage(
        EventId = 3021,
        EventName = "RedisConsumerNameLost",
        Level = LogLevel.Error,
        Message = "The lease on Redis consumer name {ConsumerName} expired or passed to another client; the consumer stops reading under it and is rebuilt under a free name"
    )]
    internal static partial void RedisConsumerNameLost(this ILogger logger, string consumerName);

    [LoggerMessage(
        EventId = 3022,
        EventName = "RedisConsumerNameReleaseFailed",
        Level = LogLevel.Warning,
        Message = "Releasing the lease on Redis consumer name {ConsumerName} failed; the name frees itself when the lease expires"
    )]
    internal static partial void RedisConsumerNameReleaseFailed(
        this ILogger logger,
        Exception exception,
        string consumerName
    );
}
