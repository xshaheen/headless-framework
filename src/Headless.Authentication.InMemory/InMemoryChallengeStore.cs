// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.UnitOfWork;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

internal sealed class InMemoryChallengeStore : IEnlistableChallengeStore
{
    private readonly Lock _gate = new();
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

    public Task<ChallengeVerifyResult> VerifyAndConsumeAsync(
        ChallengeStoreVerifyRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsNotNullOrEmpty(request.CandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            return Task.FromResult(
                _VerifyCoreLocked(
                    request.ChallengeId,
                    request.Purpose,
                    request.TenantId,
                    request.ExpectedTarget,
                    request.CandidateHashes,
                    request.SubjectStampHash,
                    now,
                    consume: true
                )
            );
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
            var now = _timeProvider.GetUtcNow();
            return Task.FromResult(
                _VerifyCoreLocked(
                    request.ChallengeId,
                    request.Purpose,
                    request.TenantId,
                    request.ExpectedTarget,
                    request.CandidateHashes,
                    request.SubjectStampHash,
                    now,
                    consume: false
                )
            );
        }
    }

    public Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        ChallengeStoreVerifyByTargetRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        var purpose = Argument.IsNotNullOrWhiteSpace(request.Purpose);
        var target = Argument.IsNotNullOrWhiteSpace(request.Target);
        var tenantId = request.TenantId;
        var computeCandidateHashes = Argument.IsNotNull(request.ComputeCandidateHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            StoredChallenge? selected = null;

            foreach (var entry in _challenges.Values)
            {
                var r = entry.Record;

                if (
                    !string.Equals(r.Purpose, purpose, StringComparison.Ordinal)
                    || !string.Equals(r.Target, target, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                if (tenantId is not null && !string.Equals(r.TenantId, tenantId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (selected is null)
                {
                    selected = entry;
                    continue;
                }

                var entryActive = r.ConsumedAt is null && r.RevokedAt is null;
                var selectedActive = selected.Record.ConsumedAt is null && selected.Record.RevokedAt is null;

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

            if (selected is null)
            {
                return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound));
            }

            var candidateHashes = computeCandidateHashes(selected.Record.ChallengeId, selected.KeyId);

            if (candidateHashes.Count == 0)
            {
                return Task.FromResult(ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.InvalidSecret));
            }

            return Task.FromResult(
                _VerifyCoreLocked(
                    selected.Record.ChallengeId,
                    purpose,
                    tenantId,
                    expectedTarget: null,
                    candidateHashes,
                    request.SubjectStampHash,
                    now,
                    consume: true
                )
            );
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

    private ChallengeVerifyResult _VerifyCoreLocked(
        Guid challengeId,
        string purpose,
        string? tenantId,
        string? expectedTarget,
        IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes,
        ReadOnlyMemory<byte>? subjectStampHash,
        DateTimeOffset now,
        bool consume
    )
    {
        if (!_challenges.TryGetValue(challengeId, out var entry))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        var record = entry.Record;

        if (!string.Equals(record.Purpose, purpose, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (tenantId is not null && !string.Equals(record.TenantId, tenantId, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.NotFound);
        }

        if (expectedTarget is not null && !string.Equals(record.Target, expectedTarget, StringComparison.Ordinal))
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.TargetMismatch);
        }

        if (record.RevokedAt is not null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Revoked);
        }

        if (record.ConsumedAt is not null)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.AlreadyConsumed);
        }

        if (record.ExpiresAt <= now)
        {
            return ChallengeVerifyResult.Failure(ChallengeVerifyFailureReason.Expired);
        }

        if (record.Attempts >= record.MaxAttempts)
        {
            return ChallengeVerifyResult.Failure(
                ChallengeVerifyFailureReason.MaxAttemptsExceeded,
                remainingAttempts: 0
            );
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
                ? ChallengeVerifyResult.Success(record)
                : ChallengeVerifyResult.Failure(
                    refusal.Value,
                    remainingAttempts: Math.Max(0, record.MaxAttempts - record.Attempts)
                );
        }

        var updated = record with { Attempts = record.Attempts + 1, ConsumedAt = refusal is null ? now : null };
        _challenges[challengeId] = entry with { Record = updated };

        return refusal is null
            ? ChallengeVerifyResult.Success(updated)
            : ChallengeVerifyResult.Failure(
                refusal.Value,
                remainingAttempts: Math.Max(0, updated.MaxAttempts - updated.Attempts)
            );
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

    private sealed record StoredChallenge(
        ChallengeRecord Record,
        byte[] SecretHash,
        string KeyId,
        byte[]? SubjectStampHash
    );
}
