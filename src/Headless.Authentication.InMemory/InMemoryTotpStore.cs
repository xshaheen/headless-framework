// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

/// <summary>
/// Thread-safe in-memory <see cref="ITotpStore"/> for development and testing. Mirrors the exact atomic semantics of
/// <c>RelationalTotpStore</c> (begin-or-reuse pending setup, enrollment-bound confirmation and monotonic step
/// advancement, and atomic recovery-code consumption). Never silently evicts confirmed authenticators.
/// </summary>
internal sealed class InMemoryTotpStore(
    TimeProvider timeProvider,
    IOptionsMonitor<InMemoryAuthenticationOptions> optionsMonitor
) : ITotpStore
{
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<InMemoryAuthenticationOptions> _optionsMonitor = Argument.IsNotNull(
        optionsMonitor
    );
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Entry> _entries = [with(StringComparer.Ordinal)];

    public Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            return Task.FromResult(_entries.TryGetValue(subjectId, out var entry) ? entry.ToRecord(now) : null);
        }
    }

    public Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsPositive(setupLifetime);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(request.SubjectId, out var existing))
            {
                if (existing.ConfirmedAt.HasValue)
                {
                    return Task.FromResult(
                        new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.AlreadyConfirmed }
                    );
                }

                if (
                    request.SetupSessionId is { } sessionId
                    && existing.SetupSessionId == sessionId
                    && existing.SetupAt + setupLifetime > now
                )
                {
                    return Task.FromResult(
                        new TotpPendingUpsertResult
                        {
                            Status = TotpPendingUpsertStatus.Reused,
                            Record = existing.ToRecord(now),
                        }
                    );
                }

                existing.TenantId = request.TenantId;
                existing.EnrollmentId = request.EnrollmentId;
                existing.EncryptedSecret = request.EncryptedSecret.ToArray();
                existing.SetupAt = now;
                existing.SetupSessionId = request.SetupSessionId;
                existing.LastUsedStep = null;

                return Task.FromResult(
                    new TotpPendingUpsertResult
                    {
                        Status = TotpPendingUpsertStatus.Created,
                        Record = existing.ToRecord(now),
                    }
                );
            }

            _EnsureCapacityForNewPendingLocked();

            var created = new Entry
            {
                SubjectId = request.SubjectId,
                TenantId = request.TenantId,
                EnrollmentId = request.EnrollmentId,
                EncryptedSecret = request.EncryptedSecret.ToArray(),
                SetupAt = now,
                SetupSessionId = request.SetupSessionId,
            };
            _entries[request.SubjectId] = created;

            return Task.FromResult(
                new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.Created, Record = created.ToRecord(now) }
            );
        }
    }

    public Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (
                !_entries.TryGetValue(subjectId, out var entry)
                || entry.EnrollmentId != enrollmentId
                || entry.ConfirmedAt.HasValue
                || entry.SetupAt + setupLifetime <= now
            )
            {
                return Task.FromResult<DateTimeOffset?>(null);
            }

            entry.ConfirmedAt = now;
            entry.SetupSessionId = null;
            entry.LastUsedStep = matchedStep;
            entry.RecoveryCodeHashes.Clear();

            foreach (var hash in recoveryCodeHashes)
            {
                entry.RecoveryCodeHashes.Add(Convert.ToHexStringLower(hash.Span));
            }

            return Task.FromResult<DateTimeOffset?>(now);
        }
    }

    public Task<bool> TryAdvanceStepAsync(
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotEmpty(enrollmentId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (
                !_entries.TryGetValue(subjectId, out var entry)
                || entry.EnrollmentId != enrollmentId
                || !entry.ConfirmedAt.HasValue
            )
            {
                return Task.FromResult(false);
            }

            if (entry.LastUsedStep.HasValue && entry.LastUsedStep.Value >= step)
            {
                return Task.FromResult(false);
            }

            entry.LastUsedStep = step;
            return Task.FromResult(true);
        }
    }

    public Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        var hex = Convert.ToHexStringLower(codeHash.Span);

        lock (_gate)
        {
            if (
                !_entries.TryGetValue(subjectId, out var entry)
                || !entry.ConfirmedAt.HasValue
                || !entry.RecoveryCodeHashes.Remove(hex)
            )
            {
                return Task.FromResult<TotpRecoveryCodeConsumeResult?>(null);
            }

            return Task.FromResult<TotpRecoveryCodeConsumeResult?>(
                new TotpRecoveryCodeConsumeResult
                {
                    SubjectId = entry.SubjectId,
                    TenantId = entry.TenantId,
                    EnrollmentId = entry.EnrollmentId,
                }
            );
        }
    }

    public Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(codeHashes);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(subjectId, out var entry) || !entry.ConfirmedAt.HasValue)
            {
                return Task.FromResult(false);
            }

            entry.RecoveryCodeHashes.Clear();

            foreach (var hash in codeHashes)
            {
                entry.RecoveryCodeHashes.Add(Convert.ToHexStringLower(hash.Span));
            }

            return Task.FromResult(true);
        }
    }

    public Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_entries.TryGetValue(subjectId, out var entry) ? entry.RecoveryCodeHashes.Count : 0);
        }
    }

    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_entries.Remove(subjectId));
        }
    }

    private void _EnsureCapacityForNewPendingLocked()
    {
        var max = _optionsMonitor.CurrentValue.MaxAuthenticators;

        if (_entries.Count < max)
        {
            return;
        }

        // Only evict unconfirmed pending setups; never silently disable confirmed MFA enrollments.
        string? candidate = null;
        var oldest = DateTimeOffset.MaxValue;

        foreach (var (key, entry) in _entries)
        {
            if (!entry.ConfirmedAt.HasValue && entry.SetupAt < oldest)
            {
                oldest = entry.SetupAt;
                candidate = key;
            }
        }

        if (candidate is not null)
        {
            _entries.Remove(candidate);
            return;
        }

        throw new InvalidOperationException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"In-memory TOTP store capacity ({max}) is full with confirmed authenticators. Increase InMemoryAuthenticationOptions.MaxAuthenticators."
            )
        );
    }

    private sealed class Entry
    {
        public required string SubjectId { get; init; }
        public string? TenantId { get; set; }
        public required Guid EnrollmentId { get; set; }
        public required byte[] EncryptedSecret { get; set; }
        public required DateTimeOffset SetupAt { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public Guid? SetupSessionId { get; set; }
        public long? LastUsedStep { get; set; }
        public HashSet<string> RecoveryCodeHashes { get; } = [with(StringComparer.Ordinal)];

        public TotpAuthenticatorStoreRecord ToRecord(DateTimeOffset storeNow) =>
            new()
            {
                SubjectId = SubjectId,
                TenantId = TenantId,
                EnrollmentId = EnrollmentId,
                EncryptedSecret = (byte[])EncryptedSecret.Clone(),
                SetupAt = SetupAt,
                ConfirmedAt = ConfirmedAt,
                SetupSessionId = SetupSessionId,
                LastUsedStep = LastUsedStep,
                StoreNow = storeNow,
            };
    }
}
