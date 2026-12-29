// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Runtime.CompilerServices;
using Headless.Caching;
using Headless.Checks;
using Headless.UnitOfWork;

namespace Headless.Idempotency.Caching;

/// <summary>
/// The cache-backed record store: one <see cref="ICache" /> entry per record key holding the whole record, changed only
/// by compare-and-swap against the exact entry a call read, one cache set per tag listing the results that carry it,
/// and one cache counter for generations.
/// </summary>
/// <remarks>
/// <para>
/// A cache holds no row lock, so this store is optimistic where the relational stores lock: a verb that "locks" a
/// record only reads it and remembers what it read, and the write verb that follows swaps the entry only if it still
/// holds that exact entry. When another caller changed it first, the write throws
/// <see cref="IdempotencyRecordConflictException" /> and the autonomous call runs again from a fresh read, so concurrent
/// admissions converge the way locked ones do: one admitted, the others in flight, replayed, or in conflict.
/// </para>
/// <para>
/// A cache cannot commit or roll back with a unit of work, so the only units this store accepts are the resource-less
/// ones it begins itself for an autonomous call. In such a unit each write applies at once and is the call's commit;
/// the call's own unit completes right after it, and a call that decides not to write rolls back a unit that holds
/// nothing. Every caller unit, and so every <c>unit.Idempotency</c> call, is refused.
/// </para>
/// <para>
/// Leases and retention are decided by the injected <see cref="TimeProvider" />, read after the entry is read: the
/// application clock, not a database clock, so two replicas with skewed clocks see a lease expire at different times.
/// Each entry lives in the cache until the later of its retention and its lease, so the cache's expiry is the purge.
/// </para>
/// </remarks>
internal sealed class CacheIdempotencyRecordStore(
    ICache cache,
    IUnitOfWorkFactory unitOfWorkFactory,
    CacheIdempotencyOptions options,
    TimeProvider timeProvider
) : IIdempotencyRecordStore
{
    internal const string EnlistedRefusal =
        "Headless.Idempotency.Caching keeps idempotency records in a cache, which cannot commit or roll back with a "
        + "unit of work, so it serves only the autonomous IIdempotentOperations calls. unit.Idempotency (an enlisted "
        + "admission, completion, release, FenceAsync, or SetRecoveryPointAsync inside a unit) needs a provider that "
        + "joins the unit: UsePostgreSql, UseSqlServer, or UseInMemory.";

    // A renewal is its own autonomous call, so it retries its own compare-and-swap. Each lost race means another write
    // to the record landed, so the bound only stops a heartbeat that keeps losing to a stream of writers.
    private const int _MaxRenewAttempts = 8;

    // The cache expiry only collects entries; the record's own instants decide everything. Capped so a retention near
    // the largest TimeSpan never overflows a cache's expiry arithmetic, and floored because caches refuse a non-positive
    // expiry.
    private static readonly TimeSpan _MaxEntryLifetime = TimeSpan.FromDays(36_500);
    private static readonly TimeSpan _MinEntryLifetime = TimeSpan.FromSeconds(1);

    // How far apart the clocks of two hosts may be, which is also how much longer a tag lists a result than the result
    // is kept. The completing host computes the listing's lifetime from its own clock, so without the extra time the
    // listing would expire while a host whose clock is behind still replays the result.
    private static readonly TimeSpan _MaxClockSkew = TimeSpan.FromMinutes(1);

    private readonly ConditionalWeakTable<IUnitOfWork, OwnedUnit> _ownedUnits = [];
    private readonly string _keyPrefix = options.KeyPrefix;
    private readonly string _generationKey = GenerationKey(options.KeyPrefix);

    #region Owned units and enlistment

    public async ValueTask<IUnitOfWork> BeginOwnedUnitAsync(CancellationToken cancellationToken = default)
    {
        var unit = await unitOfWorkFactory.BeginAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        _ownedUnits.Add(unit, new OwnedUnit());

        return unit;
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        if (!_ownedUnits.TryGetValue(unitOfWork, out _))
        {
            throw new InvalidOperationException(EnlistedRefusal);
        }
    }

    #endregion

    #region Read

    public async ValueTask<IdempotencyRecordState> LockOrAdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fingerprint);
        var unit = _Owned(unitOfWork);
        var (raw, entry) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        unit.Remember(key, raw);

        if (entry is not null)
        {
            return _State(entry, now, inserted: false);
        }

        // Absent key: draw a generation and insert the already-admitted entry via TryInsertAsync so a concurrent
        // writer causes a conflict retry rather than an overwrite.
        var generation = await _NextGenerationAsync(stored: null, cancellationToken).ConfigureAwait(false);
        now = timeProvider.GetUtcNow();
        var leaseExpiresAt = _Add(now, leaseDuration);
        var retentionUntil = _Add(now, retention);

        var admitted = new CacheIdempotencyEntry(
            IdempotencyRecordStatus.Pending,
            fingerprint.Algorithm,
            fingerprint.Hash.ToArray(),
            generation,
            leaseExpiresAt,
            Result: null,
            ResultContract: null,
            retentionUntil,
            RecoveryPoint: null,
            RecoveryState: null,
            RecoveryContract: null,
            HighestGeneration: generation
        );

        await _SwapAsync(unit, key, expected: null, admitted, now, cancellationToken).ConfigureAwait(false);

        return _State(admitted, now, inserted: true);
    }

    public async ValueTask<IdempotencyRecordState?> LockAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        var unit = _Owned(unitOfWork);
        var (raw, entry) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        unit.Remember(key, raw);

        return entry is null ? null : _State(entry, timeProvider.GetUtcNow(), inserted: false);
    }

    #endregion

    #region Admit, complete, release

    public async ValueTask<IdempotencyRecordGrant> AdmitAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        IdempotencyFingerprint fingerprint,
        TimeSpan leaseDuration,
        TimeSpan retention,
        bool keepRecoveryPoint,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(fingerprint);
        var unit = _Owned(unitOfWork);
        var read = unit.Read(key, "admit");
        var record = read is null ? null : CacheIdempotencyEntry.Deserialize(_RecordKey(key), read);

        var generation = await _NextGenerationAsync(record?.HighestGeneration, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var leaseExpiresAt = _Add(now, leaseDuration);
        var retentionUntil = record is null ? _Add(now, retention) : _Extend(record.RetentionUntil, now, retention);
        var keep = keepRecoveryPoint && record is not null;

        // Every outcome field is overwritten, which is also the in-place reset of a record past its retention.
        var admitted = new CacheIdempotencyEntry(
            IdempotencyRecordStatus.Pending,
            fingerprint.Algorithm,
            fingerprint.Hash.ToArray(),
            generation,
            leaseExpiresAt,
            Result: null,
            ResultContract: null,
            retentionUntil,
            keep ? record!.RecoveryPoint : null,
            keep ? record!.RecoveryState : null,
            keep ? record!.RecoveryContract : null,
            HighestGeneration: generation,
            keep ? record!.Tags : null
        );

        await _SwapAsync(unit, key, read, admitted, now, cancellationToken).ConfigureAwait(false);

        return new IdempotencyRecordGrant(generation, leaseExpiresAt);
    }

    public async ValueTask CompleteAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        ReadOnlyMemory<byte> result,
        string contract,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        Argument.IsNotNull(contract);
        var unit = _Owned(unitOfWork);
        var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var status = _Classify(record, now, generation);

        if (status != IdempotentLeaseStatus.Current)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, status);
        }

        // The completing generation is kept, so a second completion by the same attempt finds its own completed record
        // and is refused instead of overwriting the stored result.
        var completed = record! with
        {
            Status = IdempotencyRecordStatus.Completed,
            LeaseExpiresAt = null,
            Result = result.ToArray(),
            ResultContract = contract,
            RetentionUntil = _Extend(record.RetentionUntil, now, retention),
            RecoveryPoint = null,
            RecoveryState = null,
            RecoveryContract = null,
        };

        if (completed.Tags is { Length: > 0 } tags)
        {
            // The index goes first, because nothing repairs it once the record is completed: a process that dies before
            // the swap leaves a pending record the next attempt completes, not a result its tags never find.
            string[] members = [_TagMember(completed.RetentionUntil, key.Key)];
            var lifetime = _Lifetime(completed, now) + _MaxClockSkew;

            foreach (var tag in tags)
            {
                await cache
                    .SetAddAsync(_TagKey(key.TenantId, tag), members, lifetime, cancellationToken)
                    .ConfigureAwait(false);
            }
        }

        await _SwapAsync(unit, key, raw, completed, now, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SetRecoveryPointAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        string point,
        ReadOnlyMemory<byte> state,
        string contract,
        CancellationToken cancellationToken = default
    )
    {
        var unit = _Owned(unitOfWork);
        var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var status = _Classify(record, now, generation);

        if (status != IdempotentLeaseStatus.Current)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, status);
        }

        var recorded = record! with
        {
            RecoveryPoint = point,
            RecoveryState = state.ToArray(),
            RecoveryContract = contract,
        };

        await _SwapAsync(unit, key, raw, recorded, now, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<IdempotentLeaseStatus> ReleaseAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        TimeSpan retention,
        CancellationToken cancellationToken = default
    )
    {
        var unit = _Owned(unitOfWork);
        var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var status = _Classify(record, now, generation);

        if (status != IdempotentLeaseStatus.Current)
        {
            return status;
        }

        var released = record! with
        {
            Status = IdempotencyRecordStatus.Pending,
            Generation = null,
            LeaseExpiresAt = null,
            Result = null,
            ResultContract = null,
            RetentionUntil = _Extend(record.RetentionUntil, now, retention),
        };

        await _SwapAsync(unit, key, raw, released, now, cancellationToken).ConfigureAwait(false);

        return IdempotentLeaseStatus.Released;
    }

    #endregion

    #region Renew, peek, purge

    public async ValueTask<IdempotentLeaseRenewal> RenewAsync(
        IdempotencyRecordKey key,
        long generation,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default
    )
    {
        for (var attempt = 1; ; attempt++)
        {
            var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);

            if (record is null)
            {
                return new IdempotentLeaseRenewal(IdempotentLeaseStatus.Stale, ExpiresAt: null);
            }

            var now = timeProvider.GetUtcNow();
            var status = _Classify(record, now, generation);

            switch (status)
            {
                case IdempotentLeaseStatus.Current:
                {
                    var renewedUntil = _Add(now, leaseDuration);
                    var renewed = record with { LeaseExpiresAt = renewedUntil };

                    if (await _TrySwapAsync(key, raw, renewed, now, cancellationToken).ConfigureAwait(false))
                    {
                        return new IdempotentLeaseRenewal(IdempotentLeaseStatus.Current, renewedUntil);
                    }

                    if (attempt >= _MaxRenewAttempts)
                    {
                        throw new IdempotencyRecordConflictException(key);
                    }

                    // Another write landed first; classify again against what it wrote.
                    continue;
                }
                case IdempotentLeaseStatus.Expired:
                    return new IdempotentLeaseRenewal(status, record.LeaseExpiresAt);
                default:
                    return new IdempotentLeaseRenewal(status, ExpiresAt: null);
            }
        }
    }

    public async ValueTask<IdempotencyPeekStatus> PeekAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        var (_, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        if (record is null)
        {
            return IdempotencyPeekStatus.Absent;
        }

        var isLive =
            record is { Status: IdempotencyRecordStatus.Pending, Generation: not null } && record.LeaseExpiresAt > now;

        // A live attempt keeps its record active past retention (matching AdmitAsync, InspectAsync, and PurgeAsync).
        if (record.RetentionUntil <= now && !isLive)
        {
            return IdempotencyPeekStatus.Absent;
        }

        if (record.Status == IdempotencyRecordStatus.Completed)
        {
            return IdempotencyPeekStatus.Completed;
        }

        return isLive ? IdempotencyPeekStatus.Pending : IdempotencyPeekStatus.Released;
    }

    public async ValueTask<IdempotentResult?> GetResultAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        var (_, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);

        return
            record is { Status: IdempotencyRecordStatus.Completed, Result: { } result, ResultContract: { } contract }
            && record.RetentionUntil > timeProvider.GetUtcNow()
            ? new IdempotentResult(result, contract)
            : null;
    }

    // The purge has nothing to delete: every entry expires in the cache on its own (see PurgeAsync).
    public IdempotencyStoreInfo Info => new("Headless.Idempotency.Caching", _keyPrefix, PurgeDeletesRecords: false);

    public async ValueTask<IdempotencyRecordSnapshot?> InspectAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken = default
    )
    {
        // The entry is one frame, body included, so the whole entry is read; only its sizes leave this method.
        var (_, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();

        if (record is null)
        {
            return null;
        }

        // A pending entry naming a generation is an admitted attempt's lease, live or expired; completion and
        // release clear the expiry.
        var holdsLease = record is { Status: IdempotencyRecordStatus.Pending, Generation: not null };
        var isLive = holdsLease && record.LeaseExpiresAt > now;

        // A live attempt keeps its entry past retention (the cache expires it at the later of the two).
        if (record.RetentionUntil <= now && !isLive)
        {
            return null;
        }

        var status = record.Status switch
        {
            IdempotencyRecordStatus.Completed => IdempotencyPeekStatus.Completed,
            _ when isLive => IdempotencyPeekStatus.Pending,
            _ => IdempotencyPeekStatus.Released,
        };

        return new IdempotencyRecordSnapshot
        {
            Key = key.ToKey(),
            Status = status,
            // A release clears the generation but keeps the highest one admitted, which is the released attempt's.
            Generation = record.Generation ?? record.HighestGeneration,
            TakeoverCount = null,
            Fingerprint = new IdempotencyFingerprint(record.FingerprintAlgorithm, record.Fingerprint),
            LeaseExpiresAt = holdsLease ? record.LeaseExpiresAt : null,
            IsLeaseExpired = holdsLease && !isLive,
            RetentionUntil = record.RetentionUntil,
            ObservedAt = now,
            ResultContract = record.ResultContract,
            ResultSizeBytes = record.Result?.Length,
            RecoveryPoint = record.RecoveryPoint,
            RecoveryContract = record.RecoveryContract,
            RecoveryStateSizeBytes = record.RecoveryState?.Length,
        };
    }

    public ValueTask<int> PurgeAsync(TimeSpan olderThan, int limit, CancellationToken cancellationToken = default)
    {
        Argument.IsPositiveOrZero(olderThan);
        Argument.IsPositive(limit);

        // Every entry expires in the cache at the later of its retention and its lease, which is exactly when the
        // purge would take it, so there is never anything left to delete here.
        return ValueTask.FromResult(0);
    }

    #endregion

    #region Tags and result replacement

    public async ValueTask AddTagsAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        long generation,
        IReadOnlyList<string> tags,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(tags);
        var unit = _Owned(unitOfWork);
        var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);
        var now = timeProvider.GetUtcNow();
        var status = _Classify(record, now, generation);

        if (status != IdempotentLeaseStatus.Current)
        {
            throw new StaleAdmissionException(key.ToKey(), generation, status);
        }

        var merged = new HashSet<string>(record!.Tags ?? [], StringComparer.Ordinal);
        var added = false;

        foreach (var tag in tags)
        {
            if (merged.Add(tag))
            {
                added = true;
            }
        }

        // The tag index is not touched here: it lists results, and the completion lists its own under every tag the
        // record carries by then.
        if (added)
        {
            var updated = record with { Tags = [.. merged] };
            await _SwapAsync(unit, key, raw, updated, now, cancellationToken).ConfigureAwait(false);
        }
    }

    public async ValueTask<bool> ReplaceResultAsync(
        IUnitOfWork unitOfWork,
        IdempotencyRecordKey key,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(contract);
        var unit = _Owned(unitOfWork);
        var (raw, record) = await _ReadAsync(key, cancellationToken).ConfigureAwait(false);

        if (
            record is not { Status: IdempotencyRecordStatus.Completed }
            || (
                expectedContract is not null
                && !string.Equals(record.ResultContract, expectedContract, StringComparison.Ordinal)
            )
        )
        {
            return false;
        }

        var updated = record with { Result = result.ToArray(), ResultContract = contract };
        await _SwapAsync(unit, key, raw, updated, timeProvider.GetUtcNow(), cancellationToken).ConfigureAwait(false);

        return true;
    }

    public async ValueTask<int> ReplaceResultsByTagAsync(
        IUnitOfWork unitOfWork,
        string tenantId,
        string tag,
        ReadOnlyMemory<byte> result,
        string contract,
        string? expectedContract,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(tenantId);
        Argument.IsNotNull(tag);
        Argument.IsNotNull(contract);
        _ = _Owned(unitOfWork);

        var members = await cache
            .GetAllSetMembersAsync<string>(_TagKey(tenantId, tag), cancellationToken)
            .ConfigureAwait(false);

        if (!members.HasValue || members.Value is null || members.Value.Count == 0)
        {
            return 0;
        }

        var replacementBytes = result.ToArray();
        var replaced = 0;

        // Two completions of one operation can each have listed its key, and its result is one result.
        foreach (var key in members.Value.Select(_TagMemberKey).Distinct(StringComparer.Ordinal))
        {
            var recordKey = new IdempotencyRecordKey(tenantId, key);

            for (var attempt = 1; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var (raw, record) = await _ReadAsync(recordKey, cancellationToken).ConfigureAwait(false);

                // The index only says where to look; the record decides. A key with no such result stays listed until
                // its member expires, because the completion that listed it may be about to store the result.
                if (
                    record is not { Status: IdempotencyRecordStatus.Completed }
                    || !_HasTag(record, tag)
                    || (
                        expectedContract is not null
                        && !string.Equals(record.ResultContract, expectedContract, StringComparison.Ordinal)
                    )
                )
                {
                    break;
                }

                var updated = record with { Result = replacementBytes, ResultContract = contract };

                if (
                    await _TrySwapAsync(recordKey, raw, updated, timeProvider.GetUtcNow(), cancellationToken)
                        .ConfigureAwait(false)
                )
                {
                    replaced++;
                    break;
                }

                if (attempt >= _MaxRenewAttempts)
                {
                    // Earlier keys in the batch may already be committed in the cache, so never throw
                    // IdempotencyRecordConflictException (which signals a rolled-back whole-unit retry to
                    // IdempotentOperations and would re-run the batch from zero and under-report replaced keys).
                    throw new InvalidOperationException(
                        $"Could not replace the idempotency record for key '{recordKey.Key}' after {_MaxRenewAttempts} "
                            + "concurrent modifications; retry the tag replacement to finish any remaining keys."
                    );
                }
            }
        }

        return replaced;
    }

    #endregion

    #region Helpers

    /// <summary>The cache key of <paramref name="key" />'s record.</summary>
    internal static string RecordKey(string keyPrefix, IdempotencyRecordKey key)
    {
        // Length-prefixed, so no tenant and key can run together into another record's key.
        return string.Create(
            CultureInfo.InvariantCulture,
            $"{keyPrefix}record:{key.TenantId.Length}:{key.TenantId}{key.Key}"
        );
    }

    /// <summary>The cache key of the store-wide generation counter.</summary>
    internal static string GenerationKey(string keyPrefix)
    {
        return keyPrefix + "generation";
    }

    /// <summary>The cache set key indexing results tagged with <paramref name="tag" /> in <paramref name="tenantId" />.</summary>
    private string _TagKey(string tenantId, string tag)
    {
        // Length-prefixed, so no tenant and tag can run together into another tag set's key.
        return string.Create(CultureInfo.InvariantCulture, $"{_keyPrefix}tagged:{tenantId.Length}:{tenantId}{tag}");
    }

    /// <summary>
    /// The member that lists a result of <paramref name="key" /> kept until <paramref name="retentionUntil" />. A set
    /// holds one expiry per member and adding a member again replaces it, so the name carries the end of the retention:
    /// no completion can cut short the member of a result that another one keeps for longer.
    /// </summary>
    private static string _TagMember(DateTimeOffset retentionUntil, string key)
    {
        return string.Create(CultureInfo.InvariantCulture, $"{retentionUntil.UtcTicks}:{key}");
    }

    private static string _TagMemberKey(string member)
    {
        return member[(member.IndexOf(':', StringComparison.Ordinal) + 1)..];
    }

    private static bool _HasTag(CacheIdempotencyEntry record, string tag)
    {
        return record.Tags is { Length: > 0 } tags && Array.IndexOf(tags, tag) >= 0;
    }

    private string _RecordKey(IdempotencyRecordKey key)
    {
        return RecordKey(_keyPrefix, key);
    }

    private OwnedUnit _Owned(IUnitOfWork unitOfWork)
    {
        Argument.IsNotNull(unitOfWork);

        return _ownedUnits.TryGetValue(unitOfWork, out var unit)
            ? unit
            : throw new InvalidOperationException(EnlistedRefusal);
    }

    private async ValueTask<(byte[]? Raw, CacheIdempotencyEntry? Record)> _ReadAsync(
        IdempotencyRecordKey key,
        CancellationToken cancellationToken
    )
    {
        var cacheKey = _RecordKey(key);
        var value = await cache.GetAsync<byte[]>(cacheKey, cancellationToken).ConfigureAwait(false);

        return value is { HasValue: true, Value: { } raw }
            ? (raw, CacheIdempotencyEntry.Deserialize(cacheKey, raw))
            : (null, null);
    }

    private async ValueTask<long> _NextGenerationAsync(long? stored, CancellationToken cancellationToken)
    {
        // The counter never expires, but a cache under memory pressure may still evict it and restart it from one.
        // Never issuing a generation at or below the highest the record ever admitted keeps the key's generations
        // growing even then, and raising the counter past it keeps the next draw from repeating this one. Only losing
        // the counter and the record together can repeat a generation.
        var drawn = await cache
            .IncrementAsync(_generationKey, 1L, expiration: null, cancellationToken)
            .ConfigureAwait(false);

        if (stored is { } current && drawn <= current)
        {
            drawn = current + 1;
            await cache
                .SetIfHigherAsync(_generationKey, drawn, expiration: null, cancellationToken)
                .ConfigureAwait(false);
        }

        return drawn;
    }

    private async ValueTask _SwapAsync(
        OwnedUnit unit,
        IdempotencyRecordKey key,
        byte[]? expected,
        CacheIdempotencyEntry record,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var raw = record.Encode();

        if (!await _TrySwapAsync(key, expected, raw, record, now, cancellationToken).ConfigureAwait(false))
        {
            throw new IdempotencyRecordConflictException(key);
        }

        // A later write in the same unit compares against this one, not against what the unit first read.
        unit.Remember(key, raw);
    }

    private ValueTask<bool> _TrySwapAsync(
        IdempotencyRecordKey key,
        byte[]? expected,
        CacheIdempotencyEntry record,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        return _TrySwapAsync(key, expected, record.Encode(), record, now, cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="raw" /> only if the entry still holds <paramref name="expected" /> (absent when
    /// <see langword="null" />), and reports whether it did. A write the cache refused while the entry still held the
    /// expected text is not a lost race, so it throws instead of reporting one.
    /// </summary>
    /// <exception cref="InvalidOperationException">The cache refused the write for a reason other than a race.</exception>
    private async ValueTask<bool> _TrySwapAsync(
        IdempotencyRecordKey key,
        byte[]? expected,
        byte[] raw,
        CacheIdempotencyEntry record,
        DateTimeOffset now,
        CancellationToken cancellationToken
    )
    {
        var cacheKey = _RecordKey(key);
        var lifetime = _Lifetime(record, now);

        var swapped = expected is null
            ? await cache.TryInsertAsync(cacheKey, raw, lifetime, cancellationToken).ConfigureAwait(false)
            : await cache
                .TryReplaceIfEqualAsync(cacheKey, expected, raw, lifetime, cancellationToken)
                .ConfigureAwait(false);

        if (swapped)
        {
            return true;
        }

        var current = await cache.GetAsync<byte[]>(cacheKey, cancellationToken).ConfigureAwait(false);
        var unchanged = current is { HasValue: true, Value: { } value }
            ? expected is not null && value.AsSpan().SequenceEqual(expected)
            : expected is null;

        if (unchanged)
        {
            // The entry is exactly what this call read, so no other writer won; the cache itself declined the write,
            // for example an in-memory cache refusing an entry over its size limit. Retrying would only repeat that.
            throw new InvalidOperationException(
                $"The cache declined to store the idempotency record for key '{key.Key}' although no other writer "
                    + "changed it; check the cache's entry size and capacity limits."
            );
        }

        return false;
    }

    private static TimeSpan _Lifetime(CacheIdempotencyEntry record, DateTimeOffset now)
    {
        // Kept until the later of its retention and its lease: a live attempt whose lease outlasts the retention must
        // still find its record when it completes.
        var until = record.LeaseExpiresAt > record.RetentionUntil ? record.LeaseExpiresAt.Value : record.RetentionUntil;
        var lifetime = until - now;

        if (lifetime < _MinEntryLifetime)
        {
            return _MinEntryLifetime;
        }

        return lifetime > _MaxEntryLifetime ? _MaxEntryLifetime : lifetime;
    }

    private static IdempotencyRecordState _State(CacheIdempotencyEntry record, DateTimeOffset now, bool inserted)
    {
        return new IdempotencyRecordState(
            inserted,
            record.Status,
            new IdempotencyFingerprint(record.FingerprintAlgorithm, record.Fingerprint),
            record.Generation,
            record.LeaseExpiresAt,
            record.Result is null ? null : new IdempotentResult(record.Result, record.ResultContract ?? string.Empty),
            record.RetentionUntil,
            IsRetentionElapsed: record.RetentionUntil <= now,
            IsLeaseLive: record.LeaseExpiresAt > now,
            LastGeneration: record.HighestGeneration,
            record.RecoveryPoint is null
                ? null
                : new IdempotentRecoveryPoint(
                    record.RecoveryPoint,
                    record.RecoveryState ?? [],
                    record.RecoveryContract ?? string.Empty
                )
        )
        {
            ObservedAt = now,
        };
    }

    private static IdempotentLeaseStatus _Classify(CacheIdempotencyEntry? record, DateTimeOffset now, long generation)
    {
        if (record is null)
        {
            return IdempotentLeaseStatus.Stale;
        }

        // Only the generation that released the record sees Released; an earlier superseded attempt is Stale, matching
        // the relational and in-memory stores' RowLeaseRules semantics.
        if (record is { Status: IdempotencyRecordStatus.Pending, Generation: null })
        {
            return record.HighestGeneration == generation
                ? IdempotentLeaseStatus.Released
                : IdempotentLeaseStatus.Stale;
        }

        return IdempotencyLeaseClassifier.Classify(
            record.Status,
            record.Generation,
            record.LeaseExpiresAt > now,
            generation
        );
    }

    private static DateTimeOffset _Extend(DateTimeOffset current, DateTimeOffset now, TimeSpan retention)
    {
        // Retention only ever extends: a write sets it to the later of its current value and now plus the retention.
        var extended = _Add(now, retention);

        return extended > current ? extended : current;
    }

    private static DateTimeOffset _Add(DateTimeOffset instant, TimeSpan duration)
    {
        // Saturates instead of overflowing: an instant past the last representable one never comes anyway.
        return duration >= DateTimeOffset.MaxValue - instant ? DateTimeOffset.MaxValue : instant + duration;
    }

    #endregion

    /// <summary>
    /// What one owned unit read: the exact entry bytes per record key (<see langword="null" /> when absent), which the
    /// unit's write compares against.
    /// </summary>
    private sealed class OwnedUnit
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<IdempotencyRecordKey, byte[]?> _read = [];

        public void Remember(IdempotencyRecordKey key, byte[]? raw)
        {
            lock (_gate)
            {
                _read[key] = raw;
            }
        }

        public byte[]? Read(IdempotencyRecordKey key, string verb)
        {
            lock (_gate)
            {
                return _read.TryGetValue(key, out var raw)
                    ? raw
                    : throw new InvalidOperationException(
                        $"Could not {verb} the idempotency record '{key.Key}': this unit never read it."
                    );
            }
        }
    }
}
