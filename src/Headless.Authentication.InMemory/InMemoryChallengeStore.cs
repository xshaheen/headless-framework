// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

internal sealed class InMemoryChallengeStore : IEnlistableChallengeStore, IDisposable
{
    private readonly Lock _gate = new();

    // The in-memory stand-in for the row lock a relational verify holds: a unit that verifies a challenge keeps it until
    // the unit ends, so a second verifier waits and then sees the consumption, or the rollback.
    private readonly InMemoryRowTable<Guid, VerifyLock> _verifyLocks = new(static id => id.ToString("N"));
    private readonly Dictionary<Guid, StoredChallenge> _challenges = [];
    private readonly CommittedRows<StoredChallenge> _committed;
    private readonly TimeProvider _timeProvider;
    private readonly InMemoryAuthenticationOptions _options;

    public InMemoryChallengeStore(TimeProvider timeProvider, IOptions<InMemoryAuthenticationOptions> optionsAccessor)
    {
        _timeProvider = Argument.IsNotNull(timeProvider);
        _options = Argument.IsNotNull(optionsAccessor).Value;
        _committed = new(_challenges, () => _EvictIfAtCapacityLocked(_timeProvider.GetUtcNow()));
    }

    public Task<ChallengeRecord> CreateAsync(ChallengeStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_CreateLocked(_committed, request));
        }
    }

    public async Task<ChallengeVerifyResult> VerifyAndConsumeAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        using var held = await _verifyLocks.LockAsync(request.ChallengeId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            return _VerifyByIdLocked(_committed, request).Result;
        }
    }

    public Task<ChallengeVerifyResult> PeekAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(
                _VerifyCoreLocked(
                    _committed,
                    request.ChallengeId,
                    request.Purpose,
                    request.TenantId,
                    request.ExpectedTarget,
                    request.CandidateHashes,
                    request.SubjectStampHash,
                    consume: false
                ).Result
            );
        }
    }

    public async Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrWhiteSpace(request.Purpose);
        Argument.IsNotNullOrWhiteSpace(request.Target);
        Argument.IsNotNull(request.ComputeCandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        Guid selectedId;

        lock (_gate)
        {
            if (_SelectLatestByTargetLocked(_committed, request) is not { } selected)
            {
                return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
            }

            selectedId = selected.Record.ChallengeId;
        }

        // As on a relational engine, the selection is not locked: the lock is taken on the chosen challenge, and a
        // verifier that waited for it then finds it as the holder left it.
        using var held = await _verifyLocks.LockAsync(selectedId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            return _VerifyByTargetLocked(_committed, request, selectedId).Result;
        }
    }

    public Task<ChallengeRecord?> GetAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_challenges.TryGetValue(challengeId, out var entry) ? entry.Record : null);
        }
    }

    public Task<int> RevokeByTargetAsync(
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_RevokeByTargetLocked(_committed, purpose, target, tenantId));
        }
    }

    public Task<int> RevokeBySubjectAsync(
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_RevokeBySubjectLocked(_committed, purpose, subjectId, tenantId));
        }
    }

    public Task<ChallengePage> ListForSubjectsAsync(ChallengeListQuery query, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(query);
        cancellationToken.ThrowIfCancellationRequested();
        var subjectIds = query.SubjectIds.ToHashSet(StringComparer.Ordinal);

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var matching = _challenges
                .Values.Select(static entry => entry.Record)
                .Where(r =>
                    string.Equals(r.Purpose, query.Purpose, StringComparison.Ordinal)
                    && r.SubjectId is not null
                    && subjectIds.Contains(r.SubjectId)
                    && (query.TenantId is null || string.Equals(r.TenantId, query.TenantId, StringComparison.Ordinal))
                    && (query.IncludeEnded || (_IsUnsettled(r) && r.ExpiresAt > now && r.Attempts < r.MaxAttempts))
                )
                .OrderByDescending(static r => r.CreatedAt)
                .ThenByDescending(static r => r.ChallengeId)
                .ToList();

            return Task.FromResult(
                new ChallengePage
                {
                    Items = [.. matching.Skip(query.Offset).Take(query.Limit)],
                    TotalCount = matching.Count,
                }
            );
        }
    }

    public Task<int> DeleteForSubjectsAsync(ChallengeDeleteRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_DeleteForSubjectsLocked(_committed, request));
        }
    }

    public async Task<bool> CountFailedAttemptAsync(Guid challengeId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        using var held = await _verifyLocks.LockAsync(challengeId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            if (
                !_challenges.TryGetValue(challengeId, out var entry)
                || !_IsUnsettled(entry.Record)
                || entry.Record.Attempts >= entry.Record.MaxAttempts
            )
            {
                return false;
            }

            _challenges[challengeId] = entry with
            {
                Record = entry.Record with { Attempts = entry.Record.Attempts + 1 },
            };

            return true;
        }
    }

    public Task<bool> TryAcquireReplayMarkerAsync(
        Guid markerId,
        string purpose,
        string target,
        string? subjectId,
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotEmpty(markerId);
        Argument.IsNotNullOrWhiteSpace(purpose);
        Argument.IsNotNullOrWhiteSpace(target);
        var truncatedWindow = ChallengeRequests.ValidateReplayMarkerWindow(window);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            if (_challenges.TryGetValue(markerId, out var existing) && existing.Record.ExpiresAt > now)
            {
                return Task.FromResult(false);
            }

            _EvictIfAtCapacityLocked(now);

            var record = new ChallengeRecord
            {
                ChallengeId = markerId,
                TenantId = null,
                Purpose = purpose,
                Target = target,
                SubjectId = subjectId,
                Attempts = 0,
                MaxAttempts = 1,
                CreatedAt = now,
                ExpiresAt = now + truncatedWindow,
                ConsumedAt = null,
                RevokedAt = null,
                Metadata = null,
            };

            _challenges[markerId] = new StoredChallenge(record, new byte[32], "replay", SubjectStampHash: null);
            return Task.FromResult(true);
        }
    }

    public Task<int> PurgeExpiredAsync(TimeSpan consumedRetention, int batchSize, CancellationToken cancellationToken)
    {
        Argument.IsPositive(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var cutoff = now - consumedRetention;
            var toRemove = new List<Guid>();

            foreach (var (id, entry) in _challenges)
            {
                var r = entry.Record;

                if (
                    (r.ConsumedAt is null && r.RevokedAt is null && r.ExpiresAt <= cutoff)
                    || (r.ConsumedAt is { } consumedAt && consumedAt <= cutoff)
                    || (r.RevokedAt is { } revokedAt && revokedAt <= cutoff)
                )
                {
                    toRemove.Add(id);

                    if (toRemove.Count >= batchSize)
                    {
                        break;
                    }
                }
            }

            foreach (var id in toRemove)
            {
                _challenges.Remove(id);
            }

            return Task.FromResult(toRemove.Count);
        }
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        InMemoryEnlistment.Validate(unitOfWork, nameof(IChallengeService));
    }

    public Task<ChallengeRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _RunEnlisted(unitOfWork, rows => _CreateLocked(rows, request), cancellationToken);
    }

    public async Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        await _verifyLocks.Join(unitOfWork).LockAsync(request.ChallengeId, cancellationToken).ConfigureAwait(false);
        var staged = StagedRows<StoredChallenge>.Join(unitOfWork, _committed, _gate);

        lock (_gate)
        {
            staged.Rebase(request.ChallengeId);

            return _VerifyByIdLocked(staged, request);
        }
    }

    public async Task<ChallengeStoreVerifyOutcome> VerifyAndConsumeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrWhiteSpace(request.Purpose);
        Argument.IsNotNullOrWhiteSpace(request.Target);
        Argument.IsNotNull(request.ComputeCandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        var staged = StagedRows<StoredChallenge>.Join(unitOfWork, _committed, _gate);
        Guid selectedId;

        lock (_gate)
        {
            staged.RebaseAll();

            if (_SelectLatestByTargetLocked(staged, request) is not { } selected)
            {
                return new ChallengeStoreVerifyOutcome
                {
                    Result = ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound),
                };
            }

            selectedId = selected.Record.ChallengeId;
        }

        await _verifyLocks.Join(unitOfWork).LockAsync(selectedId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            staged.Rebase(selectedId);

            return _VerifyByTargetLocked(staged, request, selectedId);
        }
    }

    public void Dispose()
    {
        _verifyLocks.Dispose();
    }

    public Task<int> RevokeByTargetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string target,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted(
            unitOfWork,
            rows => _RevokeByTargetLocked(rows, purpose, target, tenantId),
            cancellationToken
        );
    }

    public Task<int> RevokeBySubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string purpose,
        string subjectId,
        string? tenantId,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted(
            unitOfWork,
            rows => _RevokeBySubjectLocked(rows, purpose, subjectId, tenantId),
            cancellationToken
        );
    }

    public Task<int> DeleteForSubjectsEnlistedAsync(
        IUnitOfWork unitOfWork,
        ChallengeDeleteRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        var staged = StagedRows<StoredChallenge>.Join(unitOfWork, _committed, _gate);

        lock (_gate)
        {
            // Rebase before counting so rows deleted or purged outside the unit are not counted again.
            staged.RebaseAll();

            return Task.FromResult(_DeleteForSubjectsLocked(staged, request));
        }
    }

    private Task<T> _RunEnlisted<T>(
        IUnitOfWork unitOfWork,
        Func<IRowView<StoredChallenge>, T> operation,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staged = StagedRows<StoredChallenge>.Join(unitOfWork, _committed, _gate);

        lock (_gate)
        {
            return Task.FromResult(operation(staged));
        }
    }

    private ChallengeStoreVerifyOutcome _VerifyByIdLocked(
        IRowView<StoredChallenge> rows,
        ChallengeStoreVerifyRequest request
    )
    {
        return _VerifyCoreLocked(
            rows,
            request.ChallengeId,
            request.Purpose,
            request.TenantId,
            request.ExpectedTarget,
            request.CandidateHashes,
            request.SubjectStampHash,
            consume: true
        );
    }

    private ChallengeStoreVerifyOutcome _VerifyByTargetLocked(
        IRowView<StoredChallenge> rows,
        ChallengeStoreVerifyByTargetRequest request,
        Guid selectedId
    )
    {
        if (rows.Find(selectedId) is not { } selected)
        {
            // Purged while this call waited for its lock.
            return new ChallengeStoreVerifyOutcome
            {
                Result = ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound),
            };
        }

        var candidateHashes = request.ComputeCandidateHashes(selectedId, selected.KeyId);

        if (candidateHashes.Count == 0)
        {
            return new ChallengeStoreVerifyOutcome
            {
                Result = ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret),
            };
        }

        return _VerifyCoreLocked(
            rows,
            selectedId,
            request.Purpose,
            request.TenantId,
            expectedTarget: null,
            candidateHashes,
            request.SubjectStampHash,
            consume: true
        );
    }

    /// <summary>The latest challenge of a purpose and target, preferring an unsettled one, as the relational query orders.</summary>
    private static StoredChallenge? _SelectLatestByTargetLocked(
        IRowView<StoredChallenge> rows,
        ChallengeStoreVerifyByTargetRequest request
    )
    {
        StoredChallenge? selected = null;

        foreach (var entry in rows.Rows)
        {
            var r = entry.Record;

            if (
                !string.Equals(r.Purpose, request.Purpose, StringComparison.Ordinal)
                || !string.Equals(r.Target, request.Target, StringComparison.Ordinal)
                || (
                    request.TenantId is not null
                    && !string.Equals(r.TenantId, request.TenantId, StringComparison.Ordinal)
                )
            )
            {
                continue;
            }

            if (selected is null)
            {
                selected = entry;
                continue;
            }

            var entryActive = _IsUnsettled(r);
            var selectedActive = _IsUnsettled(selected.Record);

            if (entryActive != selectedActive)
            {
                if (entryActive)
                {
                    selected = entry;
                }
            }
            else if (r.CreatedAt > selected.Record.CreatedAt)
            {
                selected = entry;
            }
        }

        return selected;
    }

    private ChallengeStoreVerifyOutcome _VerifyCoreLocked(
        IRowView<StoredChallenge> rows,
        Guid challengeId,
        string purpose,
        string? tenantId,
        string? expectedTarget,
        IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes,
        ReadOnlyMemory<byte>? subjectStampHash,
        bool consume
    )
    {
        var now = _timeProvider.GetUtcNow();

        if (rows.Find(challengeId) is not { } entry)
        {
            return _Refused(ChallengeVerifyFailureReason.NotFound);
        }

        var record = entry.Record;

        if (!string.Equals(record.Purpose, purpose, StringComparison.Ordinal))
        {
            return _Refused(ChallengeVerifyFailureReason.NotFound);
        }

        if (tenantId is not null && !string.Equals(record.TenantId, tenantId, StringComparison.Ordinal))
        {
            return _Refused(ChallengeVerifyFailureReason.NotFound);
        }

        if (expectedTarget is not null && !string.Equals(record.Target, expectedTarget, StringComparison.Ordinal))
        {
            return _Refused(ChallengeVerifyFailureReason.TargetMismatch);
        }

        if (record.RevokedAt is not null)
        {
            return _Refused(ChallengeVerifyFailureReason.Revoked);
        }

        if (record.ConsumedAt is not null)
        {
            return _Refused(ChallengeVerifyFailureReason.AlreadyConsumed);
        }

        if (record.ExpiresAt <= now)
        {
            return _Refused(ChallengeVerifyFailureReason.Expired);
        }

        if (record.Attempts >= record.MaxAttempts)
        {
            return _Refused(ChallengeVerifyFailureReason.MaxAttemptsExceeded, remainingAttempts: 0);
        }

        // The secret is checked first, so a caller without it cannot learn that the subject's stamp changed.
        ChallengeVerifyFailureReason? refusal =
            !ChallengeRequests.MatchesAny(entry.SecretHash, candidateHashes)
                ? ChallengeVerifyFailureReason.InvalidSecret
            : !ChallengeRequests.MatchesStamp(entry.SubjectStampHash, subjectStampHash)
                ? ChallengeVerifyFailureReason.SubjectStampChanged
            : null;

        if (!consume)
        {
            return refusal is null
                ? new ChallengeStoreVerifyOutcome { Result = ChallengeVerifyResult.Success(record) }
                : _Refused(refusal.Value, remainingAttempts: Math.Max(0, record.MaxAttempts - record.Attempts));
        }

        var consumes = refusal is null;

        // A unit applies this again at commit. Its verify lock keeps other verifiers off the challenge meanwhile, so the
        // row is as this call saw it unless a revoke or purge ran; the counted attempt and the consumption still land.
        rows.Write(challengeId, current =>
            current is null
                ? null
                : current with
                {
                    Record = current.Record with
                    {
                        Attempts = current.Record.Attempts + 1,
                        ConsumedAt = consumes ? current.Record.ConsumedAt ?? now : current.Record.ConsumedAt,
                    },
                }
        );

        var updated = rows.Find(challengeId)!.Record;

        return consumes
            ? new ChallengeStoreVerifyOutcome { Result = ChallengeVerifyResult.Success(updated) }
            : new ChallengeStoreVerifyOutcome
            {
                Result = ChallengeVerifyResult.Failure(
                    refusal!.Value,
                    remainingAttempts: Math.Max(0, updated.MaxAttempts - updated.Attempts)
                ),
                FailedAttemptChallengeId = challengeId,
            };
    }

    private static ChallengeStoreVerifyOutcome _Refused(
        ChallengeVerifyFailureReason reason,
        int? remainingAttempts = null
    )
    {
        return new ChallengeStoreVerifyOutcome { Result = ChallengeVerifyResult.Failure(reason, remainingAttempts) };
    }

    private ChallengeRecord _CreateLocked(IRowView<StoredChallenge> rows, ChallengeStoreCreateRequest request)
    {
        if (request.InvalidateExistingForSubject)
        {
            // Checked before the first revoke, because no transaction undoes one here.
            Argument.IsNotNull(request.SubjectId);
        }

        var now = _timeProvider.GetUtcNow();

        if (request.InvalidateExistingForTarget)
        {
            _RevokeLocked(rows, r =>
                string.Equals(r.Purpose, request.Purpose, StringComparison.Ordinal)
                && string.Equals(r.Target, request.Target, StringComparison.Ordinal)
                && string.Equals(r.TenantId, request.TenantId, StringComparison.Ordinal)
            );
        }

        if (request.InvalidateExistingForSubject)
        {
            _RevokeLocked(rows, r =>
                string.Equals(r.Purpose, request.Purpose, StringComparison.Ordinal)
                && string.Equals(r.SubjectId, request.SubjectId, StringComparison.Ordinal)
                && string.Equals(r.TenantId, request.TenantId, StringComparison.Ordinal)
            );
        }

        var record = new ChallengeRecord
        {
            ChallengeId = request.ChallengeId,
            TenantId = request.TenantId,
            Purpose = request.Purpose,
            Target = request.Target,
            SubjectId = request.SubjectId,
            Attempts = 0,
            MaxAttempts = request.MaxAttempts,
            CreatedAt = now,
            ExpiresAt = now + request.TimeToLive,
            ConsumedAt = null,
            RevokedAt = null,
            Metadata = request.Metadata is null
                ? null
                : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal),
        };

        var stored = new StoredChallenge(
            record,
            request.SecretHash.ToArray(),
            request.KeyId,
            request.SubjectStampHash?.ToArray()
        );
        rows.Write(request.ChallengeId, _ => stored);

        return record;
    }

    private int _RevokeByTargetLocked(IRowView<StoredChallenge> rows, string purpose, string target, string? tenantId)
    {
        return _RevokeLocked(rows, r =>
            string.Equals(r.Purpose, purpose, StringComparison.Ordinal)
            && string.Equals(r.Target, target, StringComparison.Ordinal)
            && (tenantId is null || string.Equals(r.TenantId, tenantId, StringComparison.Ordinal))
        );
    }

    private int _RevokeBySubjectLocked(
        IRowView<StoredChallenge> rows,
        string purpose,
        string subjectId,
        string? tenantId
    )
    {
        return _RevokeLocked(rows, r =>
            string.Equals(r.Purpose, purpose, StringComparison.Ordinal)
            && string.Equals(r.SubjectId, subjectId, StringComparison.Ordinal)
            && (tenantId is null || string.Equals(r.TenantId, tenantId, StringComparison.Ordinal))
        );
    }

    private int _RevokeLocked(IRowView<StoredChallenge> rows, Func<ChallengeRecord, bool> matches)
    {
        var now = _timeProvider.GetUtcNow();
        var active = rows.Rows.Where(entry => _IsUnsettled(entry.Record) && matches(entry.Record)).ToList();

        foreach (var entry in active)
        {
            rows.Write(
                entry.Record.ChallengeId,
                // A unit applies this at commit, when the challenge may have been consumed or purged since.
                current =>
                    current is not null && _IsUnsettled(current.Record)
                        ? current with
                        {
                            Record = current.Record with { RevokedAt = now },
                        }
                        : null
            );
        }

        return active.Count;
    }

    private int _DeleteForSubjectsLocked(IRowView<StoredChallenge> rows, ChallengeDeleteRequest request)
    {
        var now = _timeProvider.GetUtcNow();
        var subjectIds = request.SubjectIds.ToHashSet(StringComparer.Ordinal);
        var matching = rows
            .Rows.Where(entry =>
            {
                var r = entry.Record;

                return r.SubjectId is not null
                    && subjectIds.Contains(r.SubjectId)
                    && (request.Purpose is null || string.Equals(r.Purpose, request.Purpose, StringComparison.Ordinal))
                    && (
                        request.TenantId is null
                        || string.Equals(r.TenantId, request.TenantId, StringComparison.Ordinal)
                    )
                    && !_IsLiveTotpReplayMarker(r, now);
            })
            .Select(static entry => entry.Record.ChallengeId)
            .ToList();

        foreach (var id in matching)
        {
            // Re-evaluate liveness at commit so a replay marker re-acquired while a unit is open is not erased.
            rows.Remove(id, entry => !_IsLiveTotpReplayMarker(entry.Record, _timeProvider.GetUtcNow()));
        }

        return matching.Count;
    }

    private static bool _IsLiveTotpReplayMarker(ChallengeRecord record, DateTimeOffset now) =>
        string.Equals(record.Purpose, ChallengePurpose.TotpReplay, StringComparison.Ordinal) && record.ExpiresAt > now;

    private static bool _IsUnsettled(ChallengeRecord record) => record.ConsumedAt is null && record.RevokedAt is null;

    private void _EvictIfAtCapacityLocked(DateTimeOffset now)
    {
        if (_challenges.Count < _options.MaxChallenges)
        {
            return;
        }

        var expired = _challenges
            .Where(kvp =>
                kvp.Value.Record.ExpiresAt <= now
                || kvp.Value.Record.ConsumedAt is not null
                || kvp.Value.Record.RevokedAt is not null
            )
            .Select(static kvp => kvp.Key)
            .ToList();

        foreach (var id in expired)
        {
            _challenges.Remove(id);
        }

        if (_challenges.Count >= _options.MaxChallenges)
        {
            var oldest = _challenges.OrderBy(static kvp => kvp.Value.Record.CreatedAt).First().Key;
            _challenges.Remove(oldest);
        }
    }

    /// <summary>A lock-only row: the table holds no data, only the per-challenge verify locks.</summary>
    private sealed class VerifyLock;

    private sealed record StoredChallenge(
        ChallengeRecord Record,
        byte[] SecretHash,
        string KeyId,
        byte[]? SubjectStampHash
    );
}
