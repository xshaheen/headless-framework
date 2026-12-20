// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

internal sealed class InMemoryChallengeStore(
    TimeProvider timeProvider,
    IOptions<InMemoryAuthenticationOptions> optionsAccessor
) : IChallengeStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, StoredChallenge> _challenges = [];
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly InMemoryAuthenticationOptions _options = Argument.IsNotNull(optionsAccessor).Value;

    public Task<ChallengeRecord> CreateAsync(ChallengeStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            if (request.InvalidateExistingForTarget)
            {
                _RevokeByTargetLocked(request.Purpose, request.Target, request.TenantId, now);
            }

            _EvictIfAtCapacityLocked(now);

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
                Metadata = request.Metadata is null
                    ? null
                    : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal),
            };

            _challenges[request.ChallengeId] = new StoredChallenge(record, request.SecretHash.ToArray(), request.KeyId);

            return Task.FromResult(record);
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
                _VerifyAndConsumeLocked(
                    request.ChallengeId,
                    request.Purpose,
                    request.TenantId,
                    request.CandidateHashes,
                    now
                )
            );
        }
    }

    public Task<ChallengeVerifyResult> VerifyAndConsumeByTargetAsync(
        string purpose,
        string target,
        string? tenantId,
        Func<Guid, string, IReadOnlyList<ReadOnlyMemory<byte>>> computeCandidateHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(purpose);
        Argument.IsNotNullOrWhiteSpace(target);
        Argument.IsNotNull(computeCandidateHashes);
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

                var entryUnconsumed = r.ConsumedAt is null;
                var selectedUnconsumed = selected.Record.ConsumedAt is null;

                if (entryUnconsumed != selectedUnconsumed)
                {
                    if (entryUnconsumed)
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
                _VerifyAndConsumeLocked(selected.Record.ChallengeId, purpose, tenantId, candidateHashes, now)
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
            return Task.FromResult(_RevokeByTargetLocked(purpose, target, tenantId, _timeProvider.GetUtcNow()));
        }
    }

    public Task<int> PurgeExpiredAsync(int batchSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var toRemove = new List<Guid>();

            foreach (var (id, entry) in _challenges)
            {
                if (entry.Record.ExpiresAt <= now || entry.Record.ConsumedAt is not null)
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

    private ChallengeVerifyResult _VerifyAndConsumeLocked(
        Guid challengeId,
        string purpose,
        string? tenantId,
        IReadOnlyList<ReadOnlyMemory<byte>> candidateHashes,
        DateTimeOffset now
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

        var matched = false;

        foreach (var candidate in candidateHashes)
        {
            if (CryptographicOperations.FixedTimeEquals(entry.SecretHash, candidate.Span))
            {
                matched = true;
                break;
            }
        }

        var updated = record with { Attempts = record.Attempts + 1, ConsumedAt = matched ? now : null };
        entry.Record = updated;

        return matched
            ? ChallengeVerifyResult.Success(updated)
            : ChallengeVerifyResult.Failure(
                ChallengeVerifyFailureReason.InvalidSecret,
                remainingAttempts: Math.Max(0, updated.MaxAttempts - updated.Attempts)
            );
    }

    private int _RevokeByTargetLocked(string purpose, string target, string? tenantId, DateTimeOffset now)
    {
        var count = 0;

        foreach (var entry in _challenges.Values)
        {
            var r = entry.Record;

            if (
                r.ConsumedAt is null
                && string.Equals(r.Purpose, purpose, StringComparison.Ordinal)
                && string.Equals(r.Target, target, StringComparison.Ordinal)
                && string.Equals(r.TenantId, tenantId, StringComparison.Ordinal)
            )
            {
                entry.Record = r with { ConsumedAt = now };
                count++;
            }
        }

        return count;
    }

    private void _EvictIfAtCapacityLocked(DateTimeOffset now)
    {
        if (_challenges.Count < _options.MaxChallenges)
        {
            return;
        }

        var expired = _challenges
            .Where(kvp => kvp.Value.Record.ExpiresAt <= now || kvp.Value.Record.ConsumedAt is not null)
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

    private sealed class StoredChallenge(ChallengeRecord record, byte[] secretHash, string keyId)
    {
        public ChallengeRecord Record { get; set; } = record;
        public byte[] SecretHash { get; } = secretHash;
        public string KeyId { get; } = keyId;
    }
}
