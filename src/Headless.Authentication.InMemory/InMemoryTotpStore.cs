// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

/// <summary>
/// Thread-safe in-memory <see cref="ITotpStore"/> for development and testing. Mirrors the exact atomic semantics of
/// <c>RelationalTotpStore</c> (protected pending upsert, setup-lifetime confirmation, monotonic step advancement, and
/// single-use recovery-code consumption).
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
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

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

    public Task<TotpAuthenticatorStoreRecord?> UpsertPendingAsync(
        TotpStorePendingRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (_entries.TryGetValue(request.SubjectId, out var existing))
            {
                if (existing.ConfirmedAt.HasValue)
                {
                    return Task.FromResult<TotpAuthenticatorStoreRecord?>(null);
                }

                existing.TenantId = request.TenantId;
                existing.EncryptedSecret = request.EncryptedSecret.ToArray();
                existing.SetupAt = now;
                existing.SetupSessionId = request.SetupSessionId;
                existing.LastUsedStep = null;

                return Task.FromResult<TotpAuthenticatorStoreRecord?>(existing.ToRecord(now));
            }

            _EvictIfFullLocked();

            var created = new Entry
            {
                SubjectId = request.SubjectId,
                TenantId = request.TenantId,
                EncryptedSecret = request.EncryptedSecret.ToArray(),
                SetupAt = now,
                SetupSessionId = request.SetupSessionId,
            };
            _entries[request.SubjectId] = created;

            return Task.FromResult<TotpAuthenticatorStoreRecord?>(created.ToRecord(now));
        }
    }

    public Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);
        cancellationToken.ThrowIfCancellationRequested();

        var now = _timeProvider.GetUtcNow();

        lock (_gate)
        {
            if (
                !_entries.TryGetValue(subjectId, out var entry)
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

    public Task<bool> TryAdvanceStepAsync(string subjectId, long step, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            if (!_entries.TryGetValue(subjectId, out var entry) || !entry.ConfirmedAt.HasValue)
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

    public Task<bool> TryConsumeRecoveryCodeAsync(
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
            if (!_entries.TryGetValue(subjectId, out var entry) || !entry.ConfirmedAt.HasValue)
            {
                return Task.FromResult(false);
            }

            return Task.FromResult(entry.RecoveryCodeHashes.Remove(hex));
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

    private void _EvictIfFullLocked()
    {
        var max = _optionsMonitor.CurrentValue.MaxAuthenticators;

        if (_entries.Count < max)
        {
            return;
        }

        // Prefer evicting the oldest unconfirmed pending setup first so confirmed enrollments stay intact.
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

        if (candidate is null)
        {
            foreach (var (key, entry) in _entries)
            {
                if (entry.SetupAt < oldest)
                {
                    oldest = entry.SetupAt;
                    candidate = key;
                }
            }
        }

        if (candidate is not null)
        {
            _entries.Remove(candidate);
        }
    }

    private sealed class Entry
    {
        public required string SubjectId { get; init; }
        public string? TenantId { get; set; }
        public required byte[] EncryptedSecret { get; set; }
        public required DateTimeOffset SetupAt { get; set; }
        public DateTimeOffset? ConfirmedAt { get; set; }
        public Guid? SetupSessionId { get; set; }
        public long? LastUsedStep { get; set; }
        public HashSet<string> RecoveryCodeHashes { get; } = new(StringComparer.Ordinal);

        public TotpAuthenticatorStoreRecord ToRecord(DateTimeOffset storeNow) =>
            new()
            {
                SubjectId = SubjectId,
                TenantId = TenantId,
                EncryptedSecret = (byte[])EncryptedSecret.Clone(),
                SetupAt = SetupAt,
                ConfirmedAt = ConfirmedAt,
                SetupSessionId = SetupSessionId,
                LastUsedStep = LastUsedStep,
                StoreNow = storeNow,
            };
    }
}
