// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;

namespace Headless.DistributedLocks.InMemory;

/// <summary>
/// In-process reader-writer lock storage backed by per-resource state dictionaries and
/// <see cref="TimeProvider"/>-based TTL expiry.
/// </summary>
/// <remarks>
/// <para>
/// Suitable for unit tests, local development, and single-instance applications only. This implementation
/// does <b>not</b> coordinate across application instances or processes — it must not be used in
/// horizontally-scaled deployments where multiple processes share the same named resources.
/// </para>
/// <para>
/// Thread-safety is achieved with a per-resource <see langword="lock"/> that serialises all read/write
/// state mutations. The implementation enforces writer-preference: when a writer is
/// waiting, new readers are blocked until the writer acquires and releases the resource.
/// </para>
/// <para>
/// Expiry follows the <see cref="TimeProvider"/>'s monotonic timestamp, so a wall-clock step does not move
/// it. A resource entry with no reader, no writer, and no writer-waiting marker is removed under its lock and
/// flagged, and any caller that then locks the flagged entry re-fetches the current one, so idle resources do
/// not accumulate.
/// </para>
/// <para>
/// Lease IDs must not contain the <c>':'</c> character because it is used as the delimiter for the
/// writer-waiting marker suffix.
/// </para>
/// </remarks>
/// <param name="timeProvider">The time source used to compute and evaluate TTL expiry timestamps.</param>
internal sealed class InMemoryDistributedReadWriteLockStorage(TimeProvider timeProvider)
    : IDistributedReadWriteLockStorage
{
    private readonly ConcurrentDictionary<string, ResourceState> _resources = new(StringComparer.Ordinal);

    /// <summary>The number of per-resource entries currently held in memory, live or not yet pruned.</summary>
    internal int EntryCount => _resources.Count;

    /// <summary>
    /// Atomically acquires a shared (read) lease on <paramref name="resource"/> for the caller
    /// identified by <paramref name="leaseId"/> when no writer holds the resource and no
    /// writer-waiting marker is present (writer-preference).
    /// </summary>
    /// <param name="resource">The resource name to read-lock. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">
    /// A caller-supplied identifier for this read lease. Must not be <see langword="null"/>,
    /// empty, or contain <c>':'</c>.
    /// </param>
    /// <param name="ttl">
    /// Optional time-to-live for the read lease. Read leases always carry a finite TTL in practice;
    /// the higher-level provider clamps <see langword="null"/> to a default before reaching this
    /// method.
    /// </param>
    /// <param name="cancellationToken">Token to observe for cancellation before acquiring.</param>
    /// <returns>
    /// <see langword="true"/> when the read lease is granted; <see langword="false"/> when a writer
    /// holds the resource or a writer-waiting marker is present.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> TryAcquireReadAsync(
        string resource,
        string leaseId,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            var state = _resources.GetOrAdd(resource, static _ => new ResourceState());

            lock (state)
            {
                if (state.Removed)
                {
                    // Another caller dropped this idle entry between GetOrAdd and the lock; a grant here
                    // would live in a state no one else can see.
                    continue;
                }

                _PruneExpired(state);

                if (state.Writer is not null || state.WaitingWriters.Count > 0)
                {
                    return ValueTask.FromResult(false);
                }

                state.Readers[leaseId] = new LeaseEntry(LeaseDeadline.StartNow(timeProvider, ttl));

                return ValueTask.FromResult(true);
            }
        }
    }

    /// <summary>
    /// Atomically refreshes the TTL on the caller's read lease for <paramref name="resource"/>,
    /// provided no writer-waiting marker is present. The TTL is never shortened (only extended).
    /// Read leases may not be promoted to non-expiring: a <see langword="null"/> <paramref name="ttl"/>
    /// keeps the existing finite expiry rather than making the lease infinite.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The caller's current read-lease ID. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="ttl">
    /// The desired new TTL. When <see langword="null"/> the existing expiry is preserved rather than
    /// promoting the lease to infinite.
    /// </param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when the lease was found and the TTL was refreshed;
    /// <see langword="false"/> when the key does not exist, the lease has expired or been released,
    /// or a writer-waiting marker is present.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> TryExtendReadAsync(
        string resource,
        string leaseId,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        while (_resources.TryGetValue(resource, out var state))
        {
            lock (state)
            {
                if (state.Removed)
                {
                    continue;
                }

                _PruneExpired(state);

                if (!state.Readers.TryGetValue(leaseId, out var existing))
                {
                    _RemoveIfIdle(resource, state);

                    return ValueTask.FromResult(false);
                }

                if (state.WaitingWriters.Count > 0)
                {
                    return ValueTask.FromResult(false);
                }

                // Readers must always carry a finite TTL: a null ttl keeps the existing finite expiry rather
                // than promoting the lease to infinite, which would let a zombie reader block writers forever.
                state.Readers[leaseId] = new LeaseEntry(
                    Deadline: _ExtendDeadline(
                        existing.Deadline,
                        LeaseDeadline.StartNow(timeProvider, ttl),
                        allowInfinite: false
                    )
                );

                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <summary>
    /// Removes the caller's read lease for <paramref name="resource"/>. Idempotent — calling on a
    /// lease that has already been released, expired, or never existed succeeds without throwing.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The caller's read-lease ID. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask ReleaseReadAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        while (_resources.TryGetValue(resource, out var state))
        {
            lock (state)
            {
                if (state.Removed)
                {
                    continue;
                }

                _PruneExpired(state);
                state.Readers.Remove(leaseId);
                _RemoveIfIdle(resource, state);

                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Atomically acquires an exclusive write lease on <paramref name="resource"/> when no readers
    /// and no other writer hold the resource. When readers are present, plants or refreshes the
    /// writer-waiting marker derived from <paramref name="waitingId"/> (writer-preference), using
    /// <paramref name="markerTtl"/> so that an abandoned writer does not block readers for the full
    /// lease window.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">
    /// A caller-supplied identifier for this write lease. Must not be <see langword="null"/>,
    /// empty, or contain <c>':'</c>.
    /// </param>
    /// <param name="waitingId">
    /// The writer-waiting marker ID to plant when readers are present. Must not be
    /// <see langword="null"/> or empty.
    /// </param>
    /// <param name="ttl">Optional TTL for the write lease itself. <see langword="null"/> means no expiry.</param>
    /// <param name="markerTtl">Optional TTL for the writer-waiting marker. <see langword="null"/> means no expiry.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before acquiring.</param>
    /// <returns>
    /// <see langword="true"/> when the exclusive write lease is granted; <see langword="false"/> when
    /// another writer already holds the resource or when readers are present (in which case the
    /// writer-waiting marker is planted and the caller should retry).
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/>, <paramref name="leaseId"/>, or <paramref name="waitingId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/>, <paramref name="leaseId"/>, or <paramref name="waitingId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> TryAcquireWriteAsync(
        string resource,
        string leaseId,
        string waitingId,
        TimeSpan? ttl = null,
        TimeSpan? markerTtl = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        Argument.IsNotNullOrEmpty(waitingId);
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            var state = _resources.GetOrAdd(resource, static _ => new ResourceState());

            lock (state)
            {
                if (state.Removed)
                {
                    // Another caller dropped this idle entry between GetOrAdd and the lock; a grant or marker
                    // here would live in a state no one else can see.
                    continue;
                }

                _PruneExpired(state);

                if (state.Writer is not null)
                {
                    return ValueTask.FromResult(false);
                }

                if (state.Readers.Count is 0)
                {
                    state.Writer = new WriterEntry(leaseId, LeaseDeadline.StartNow(timeProvider, ttl));
                    // A successful claim drops any pending waiting markers (mirrors Redis's single-key overwrite).
                    state.WaitingWriters.Clear();

                    return ValueTask.FromResult(true);
                }

                // Track concurrent waiting writers (capped at 64, matching Redis) and refresh an active waiter's
                // marker on retry without shortening an existing later/infinite deadline.
                var candidateMarkerDeadline = LeaseDeadline.StartNow(timeProvider, markerTtl);
                if (state.WaitingWriters.TryGetValue(waitingId, out var existingMarkerDeadline))
                {
                    state.WaitingWriters[waitingId] = _ExtendDeadline(
                        existingMarkerDeadline,
                        candidateMarkerDeadline,
                        allowInfinite: true
                    );
                }
                else if (state.WaitingWriters.Count < 64)
                {
                    state.WaitingWriters[waitingId] = candidateMarkerDeadline;
                }

                return ValueTask.FromResult(false);
            }
        }
    }

    /// <summary>
    /// Atomically refreshes the TTL on the caller's exclusive write lease for <paramref name="resource"/>.
    /// The TTL is never shortened (only extended). Writers may hold non-expiring leases: a
    /// <see langword="null"/> <paramref name="ttl"/> promotes the lease to infinite.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The caller's current write-lease ID. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="ttl">
    /// The desired new TTL. When <see langword="null"/> the lease becomes non-expiring (allowed for
    /// writers unlike readers).
    /// </param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when the stored writer ID matches <paramref name="leaseId"/> and the
    /// TTL was refreshed; <see langword="false"/> when the key does not exist, the lease has expired
    /// or been released, or the stored writer ID does not match.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> TryExtendWriteAsync(
        string resource,
        string leaseId,
        TimeSpan? ttl = null,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        while (_resources.TryGetValue(resource, out var state))
        {
            lock (state)
            {
                if (state.Removed)
                {
                    continue;
                }

                _PruneExpired(state);

                if (
                    state.Writer is not { } existing
                    || !string.Equals(existing.LeaseId, leaseId, StringComparison.Ordinal)
                )
                {
                    _RemoveIfIdle(resource, state);

                    return ValueTask.FromResult(false);
                }

                // Writers may hold infinite leases, so a null ttl is allowed to extend to non-expiring.
                state.Writer = existing with
                {
                    Deadline = _ExtendDeadline(
                        existing.Deadline,
                        LeaseDeadline.StartNow(timeProvider, ttl),
                        allowInfinite: true
                    ),
                };

                return ValueTask.FromResult(true);
            }
        }

        return ValueTask.FromResult(false);
    }

    /// <summary>
    /// Releases the caller's exclusive write lease for <paramref name="resource"/> and clears both
    /// the held writer ID and the writer-waiting marker derived from the same
    /// <paramref name="leaseId"/> so a cancelled queued writer does not strand the resource
    /// until TTL expiry. Idempotent — does not throw when the stored ID does not match or the key
    /// no longer exists.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The caller's write-lease ID. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask ReleaseWriteAsync(string resource, string leaseId, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        while (_resources.TryGetValue(resource, out var state))
        {
            lock (state)
            {
                if (state.Removed)
                {
                    continue;
                }

                _PruneExpired(state);

                if (state.Writer is { } writer && string.Equals(writer.LeaseId, leaseId, StringComparison.Ordinal))
                {
                    state.Writer = null;
                }

                var waitingId = DistributedLockCoreHelpers.GetWriterWaitingId(leaseId);
                state.WaitingWriters.Remove(waitingId);

                _RemoveIfIdle(resource, state);

                break;
            }
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="leaseId"/> is currently present in the
    /// reader set for <paramref name="resource"/>. Intended for monitoring self-validation by an
    /// existing lease holder — callers must treat the result as advisory because the TTL can expire
    /// between this read and any subsequent action.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The read-lease ID to check. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="leaseId"/> is in the reader set and has not
    /// expired; <see langword="false"/> otherwise.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> ValidateReadAsync(
        string resource,
        string leaseId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_resources.TryGetValue(resource, out var state))
        {
            return ValueTask.FromResult(false);
        }

        lock (state)
        {
            _PruneExpired(state);
            _RemoveIfIdle(resource, state);

            return ValueTask.FromResult(state.Readers.ContainsKey(leaseId));
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when the stored writer ID for <paramref name="resource"/>
    /// matches <paramref name="leaseId"/> exactly. The writer-waiting marker is excluded — only a
    /// fully promoted writer satisfies this check. Intended for monitoring self-validation; advisory
    /// because the TTL can expire between this read and any subsequent action.
    /// </summary>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="leaseId">The write-lease ID to check. Must not be <see langword="null"/>, empty, or contain <c>':'</c>.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when the live writer matches <paramref name="leaseId"/>;
    /// <see langword="false"/> otherwise.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> or <paramref name="leaseId"/> is empty.</exception>
    /// <exception cref="InvalidOperationException">Thrown when <paramref name="leaseId"/> contains <c>':'</c>.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> ValidateWriteAsync(
        string resource,
        string leaseId,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNullOrEmpty(resource);
        _ValidateLockId(leaseId);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_resources.TryGetValue(resource, out var state))
        {
            return ValueTask.FromResult(false);
        }

        lock (state)
        {
            _PruneExpired(state);
            _RemoveIfIdle(resource, state);

            return ValueTask.FromResult(
                state.Writer is { } writer && string.Equals(writer.LeaseId, leaseId, StringComparison.Ordinal)
            );
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when at least one reader currently holds
    /// <paramref name="resource"/>. Point-in-time inspection only — do not use for correctness
    /// decisions; use <see cref="TryAcquireWriteAsync"/> or a held lease's validate methods instead.
    /// </summary>
    /// <remarks>
    /// Expired reader entries are pruned before checking, so the result reflects only live leases
    /// at the moment of the call.
    /// </remarks>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when one or more non-expired readers are present;
    /// <see langword="false"/> otherwise.
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> IsReadLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(resource);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_resources.TryGetValue(resource, out var state))
        {
            return ValueTask.FromResult(false);
        }

        lock (state)
        {
            _PruneExpired(state);
            _RemoveIfIdle(resource, state);

            return ValueTask.FromResult(state.Readers.Count > 0);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> only when a real writer (not the writer-waiting marker)
    /// currently holds <paramref name="resource"/>. Point-in-time inspection only — do not use for
    /// correctness decisions.
    /// </summary>
    /// <remarks>
    /// Expired writer entries are pruned before checking, so the result reflects only the live
    /// writer at the moment of the call.
    /// </remarks>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>
    /// <see langword="true"/> when a non-expired promoted writer is present;
    /// <see langword="false"/> otherwise (including when only a writer-waiting marker is set).
    /// </returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<bool> IsWriteLockedAsync(string resource, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(resource);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_resources.TryGetValue(resource, out var state))
        {
            return ValueTask.FromResult(false);
        }

        lock (state)
        {
            _PruneExpired(state);
            _RemoveIfIdle(resource, state);

            return ValueTask.FromResult(state.Writer is not null);
        }
    }

    /// <summary>
    /// Returns the current non-expired reader count for <paramref name="resource"/>. Point-in-time
    /// inspection only — the count can change concurrently; do not use for correctness decisions.
    /// </summary>
    /// <remarks>
    /// Expired reader entries are pruned before counting, so the result reflects only live leases
    /// at the moment of the call.
    /// </remarks>
    /// <param name="resource">The resource name. Must not be <see langword="null"/> or empty.</param>
    /// <param name="cancellationToken">Token to observe for cancellation before the operation.</param>
    /// <returns>The number of non-expired readers currently holding <paramref name="resource"/>.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="resource"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">Thrown when <paramref name="resource"/> is empty.</exception>
    /// <exception cref="OperationCanceledException">Thrown when <paramref name="cancellationToken"/> is already cancelled.</exception>
    public ValueTask<long> GetReaderCountAsync(string resource, CancellationToken cancellationToken = default)
    {
        Argument.IsNotNullOrEmpty(resource);
        cancellationToken.ThrowIfCancellationRequested();

        if (!_resources.TryGetValue(resource, out var state))
        {
            return ValueTask.FromResult(0L);
        }

        lock (state)
        {
            _PruneExpired(state);
            _RemoveIfIdle(resource, state);

            return ValueTask.FromResult((long)state.Readers.Count);
        }
    }

    private LeaseDeadline? _ExtendDeadline(LeaseDeadline? existing, LeaseDeadline? candidate, bool allowInfinite)
    {
        if (existing is null)
        {
            return existing;
        }

        // An infinite (null) candidate only wins where infinite leases are allowed (writers); for readers it
        // collapses to "keep the existing finite expiry" so the lease never becomes non-expiring.
        if (candidate is null)
        {
            return allowInfinite ? null : existing;
        }

        return candidate.Value.IsLaterThan(existing.Value, timeProvider) ? candidate : existing;
    }

    private void _PruneExpired(ResourceState state)
    {
        List<string>? expiredReaders = null;

        foreach (var (leaseId, entry) in state.Readers)
        {
            if (_IsExpired(entry.Deadline))
            {
                expiredReaders ??= [];
                expiredReaders.Add(leaseId);
            }
        }

        if (expiredReaders is not null)
        {
            foreach (var leaseId in expiredReaders)
            {
                state.Readers.Remove(leaseId);
            }
        }

        if (state.Writer is { } writer && _IsExpired(writer.Deadline))
        {
            state.Writer = null;
        }

        if (state.WaitingWriters.Count > 0)
        {
            List<string>? expiredWaiters = null;

            foreach (var (waitingId, deadline) in state.WaitingWriters)
            {
                if (_IsExpired(deadline))
                {
                    expiredWaiters ??= [];
                    expiredWaiters.Add(waitingId);
                }
            }

            if (expiredWaiters is not null)
            {
                foreach (var waitingId in expiredWaiters)
                {
                    state.WaitingWriters.Remove(waitingId);
                }
            }
        }
    }

    private bool _IsExpired(LeaseDeadline? deadline)
    {
        return deadline is { } value && value.IsExpired(timeProvider);
    }

    /// <summary>
    /// Drops an entry with no reader, writer, or writer-waiting marker. The caller must hold the lock on
    /// <paramref name="state"/>. A live marker keeps the entry so writer preference survives the last reader.
    /// </summary>
    private void _RemoveIfIdle(string resource, ResourceState state)
    {
        if (state.Readers.Count > 0 || state.Writer is not null || state.WaitingWriters.Count > 0 || state.Removed)
        {
            return;
        }

        // Flag first so a caller that already fetched this instance retries against the dictionary instead
        // of granting into a detached state. Removal is by key and instance, so a newer entry is never hit.
        state.Removed = true;
        _resources.TryRemove(new KeyValuePair<string, ResourceState>(resource, state));
    }

    private static void _ValidateLockId(string leaseId)
    {
        Argument.IsNotNullOrEmpty(leaseId);
        Ensure.False(
            leaseId.Contains(':', StringComparison.Ordinal),
            "Reader-writer lock ids cannot contain ':' because it conflicts with the writer-waiting suffix delimiter."
        );
    }

    private sealed class ResourceState
    {
        public Dictionary<string, LeaseEntry> Readers { get; } = [with(StringComparer.Ordinal)];

        public WriterEntry? Writer { get; set; }

        public Dictionary<string, LeaseDeadline?> WaitingWriters { get; } = [with(StringComparer.Ordinal)];

        public bool Removed { get; set; }
    }

    private sealed record LeaseEntry(LeaseDeadline? Deadline);

    private sealed record WriterEntry(string LeaseId, LeaseDeadline? Deadline);
}
