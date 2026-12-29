// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Threading;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// The in-memory stand-in for a database transaction, kept as unit-local state on one unit of work. It holds every key
/// the unit locked until the unit ends, and keeps the unit's writes to itself until the unit completes, when they
/// replace the committed rows. A rollback or an abandoned unit drops the writes and releases the keys.
/// </summary>
/// <remarks>
/// A key the unit already holds is not locked again, so one unit can fence and then settle, or lock and then admit, the
/// same key. Reads inside the unit see its own uncommitted writes first.
/// </remarks>
internal sealed class UnitRowTransaction<TKey, TRow> : IDisposable, IUnitOfWorkFailureCleanup
    where TKey : notnull
    where TRow : class
{
    private readonly Lock _gate = new();
    private readonly Dictionary<TKey, (KeyedAsyncLock.Releaser Releaser, int Depth)> _held = [];
    private readonly Dictionary<TKey, Task> _inFlight = [];
    private readonly Dictionary<TKey, TRow?> _staged = [];
    private DateTimeOffset _lastReading = DateTimeOffset.MinValue;
    private bool _ended;

    public UnitRowTransaction(IUnitOfWork unitOfWork, InMemoryRowTable<TKey, TRow> table)
    {
        Table = table;

        // Registered when the unit first touches this table, the same shape as the in-memory outbox buffer: the
        // writes join the table only once the unit completes, and a failed unit releases its locks before OnFailed
        // callbacks run (matching relational rollback).
        unitOfWork.OnCompleted(_CommitAsync);
        unitOfWork.OnFailed(_ =>
        {
            Dispose();

            return ValueTask.CompletedTask;
        });
    }

    public InMemoryRowTable<TKey, TRow> Table { get; }

    /// <summary>Takes the key's lock for the rest of the unit, waiting for any other holder.</summary>
    /// <exception cref="InvalidOperationException">The unit ended while the call waited.</exception>
    public async ValueTask LockAsync(TKey key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        while (true)
        {
            Task? existing;
            TaskCompletionSource? ownedAcquisition = null;

            lock (_gate)
            {
                _ThrowIfEnded();

                if (_held.TryGetValue(key, out var held))
                {
                    _held[key] = (held.Releaser, held.Depth + 1);
                    return;
                }

                if (_inFlight.TryGetValue(key, out existing))
                {
                    // Another call on this same unit is already acquiring this key; wait for it to settle so this
                    // unit never queues a second time on the underlying lock and deadlocks against itself.
                }
                else
                {
                    ownedAcquisition = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _inFlight[key] = ownedAcquisition.Task;
                }
            }

            if (existing is not null)
            {
                await existing.WaitAsync(cancellationToken).ConfigureAwait(false);

                continue;
            }

            KeyedAsyncLock.Releaser? acquired = null;

            try
            {
                var releaser = await Table.LockAsync(key, cancellationToken).ConfigureAwait(false);
                acquired = releaser;

                lock (_gate)
                {
                    _inFlight.Remove(key);

                    if (_ended)
                    {
                        releaser.Dispose();
                        acquired = null;
                        _ThrowIfEnded();
                    }

                    if (_held.TryGetValue(key, out var existingHeld))
                    {
                        releaser.Dispose();
                        _held[key] = (existingHeld.Releaser, existingHeld.Depth + 1);
                    }
                    else
                    {
                        _held.Add(key, (releaser, 1));
                    }

                    acquired = null;
                }

                return;
            }
            catch
            {
                acquired?.Dispose();

                lock (_gate)
                {
                    _inFlight.Remove(key);
                }

                throw;
            }
            finally
            {
                ownedAcquisition!.TrySetResult();
            }
        }
    }

    /// <summary>
    /// Takes the key's lock for the rest of the unit only if no one else holds it, and reports whether the unit now
    /// holds it.
    /// </summary>
    public bool TryLock(TKey key)
    {
        lock (_gate)
        {
            _ThrowIfEnded();

            if (_held.TryGetValue(key, out var held))
            {
                _held[key] = (held.Releaser, held.Depth + 1);
                return true;
            }

            if (_inFlight.ContainsKey(key))
            {
                return false;
            }

            if (Table.TryLock(key) is not { } releaser)
            {
                return false;
            }

            _held.Add(key, (releaser, 1));

            return true;
        }
    }

    /// <summary>
    /// Releases one acquisition of a key this unit locked without writing, so a skipped candidate is not held
    /// needlessly while preserving any earlier acquisition on the same unit.
    /// </summary>
    public void Unlock(TKey key)
    {
        lock (_gate)
        {
            if (!_held.TryGetValue(key, out var held))
            {
                return;
            }

            if (held.Depth > 1)
            {
                _held[key] = (held.Releaser, held.Depth - 1);
                return;
            }

            if (!_staged.ContainsKey(key))
            {
                _held.Remove(key);
                held.Releaser.Dispose();
            }
        }
    }

    /// <summary>
    /// Reads <paramref name="clock" /> for this unit, never earlier than a reading the unit already took. One unit can
    /// make several store calls that build on each other (an admission inserts a record and then admits it; a grant is
    /// renewed, or a fence is followed by a settlement), and a wall clock can step back between them. Without this, a
    /// later call would decide on an instant before one the unit already acted on, as a database transaction's clock
    /// never does.
    /// </summary>
    public DateTimeOffset Now(TimeProvider clock)
    {
        var now = clock.GetUtcNow();

        lock (_gate)
        {
            if (now < _lastReading)
            {
                now = _lastReading;
            }

            _lastReading = now;

            return now;
        }
    }

    /// <summary>Reads the row as this unit sees it: its own uncommitted write first, then the committed row.</summary>
    public TRow? Read(TKey key)
    {
        lock (_gate)
        {
            return _staged.TryGetValue(key, out var staged) ? staged : Table.Read(key);
        }
    }

    /// <summary>Records a write, or a delete for <see langword="null" />, on a key this unit holds.</summary>
    public void Stage(TKey key, TRow? row)
    {
        lock (_gate)
        {
            _ThrowIfEnded();

            if (!_held.ContainsKey(key))
            {
                throw new InvalidOperationException("An in-memory write must hold its key's lock first.");
            }

            _staged[key] = row;
        }
    }

    /// <summary>Drops the uncommitted writes and releases every key; the unit-local state's end on either outcome.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _ended = true;
            _staged.Clear();
            _ReleaseAll();
        }
    }

    void IUnitOfWorkFailureCleanup.ReleaseBeforeFailureDrain() => Dispose();

    private ValueTask _CommitAsync()
    {
        lock (_gate)
        {
            foreach (var (key, row) in _staged)
            {
                Table.Write(key, row);
            }

            _staged.Clear();

            // Released here rather than when the unit disposes its state after the whole completion drain: another
            // completion callback waiting on one of these keys would otherwise wait on this drain forever.
            _ended = true;
            _ReleaseAll();
        }

        return ValueTask.CompletedTask;
    }

    private void _ReleaseAll()
    {
        foreach (var (releaser, _) in _held.Values)
        {
            releaser.Dispose();
        }

        _held.Clear();
    }

    private void _ThrowIfEnded()
    {
        if (_ended)
        {
            throw new InvalidOperationException(
                "The unit of work already ended, so its in-memory writes can no longer be staged or locked."
            );
        }
    }
}
