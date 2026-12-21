// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

#pragma warning disable MA0048 // Topic file: TOTP replay guard interface and default bounded/durable implementations.

/// <summary>
/// Prevents replay of an accepted TOTP code inside its validity window. When an <see cref="IChallengeStore"/> is
/// registered, Headless automatically wires a durable store-backed implementation suitable for multi-replica hosts;
/// otherwise it falls back to a bounded in-memory guard.
/// </summary>
[PublicAPI]
public interface ITotpReplayGuard
{
    /// <summary>
    /// Atomically records (<paramref name="subjectId"/>, <paramref name="code"/>) as used for
    /// <paramref name="window"/>. Returns <see langword="false"/> if the same code was already accepted inside the
    /// window.
    /// </summary>
    Task<bool> TryAcquireAsync(string subjectId, string code, TimeSpan window, CancellationToken cancellationToken);
}

internal sealed class ChallengeStoreTotpReplayGuard(IChallengeStore challengeStore) : ITotpReplayGuard
{
    private static readonly ReadOnlyMemory<byte> _StoredSentinelHash = Enumerable.Repeat((byte)0x5A, 32).ToArray();
    private static readonly ReadOnlyMemory<byte>[] _ProbeMismatchHashes = [Enumerable.Repeat((byte)0xA5, 32).ToArray()];

    private readonly IChallengeStore _challengeStore = Argument.IsNotNull(challengeStore);

    public async Task<bool> TryAcquireAsync(
        string subjectId,
        string code,
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNullOrWhiteSpace(code);
        Argument.IsPositive(window);
        cancellationToken.ThrowIfCancellationRequested();

        // Hash the subject and code so plaintext TOTP codes never reach the database.
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{subjectId}|{code}")));

        // Probe the store under its row lock with a non-matching hash so an active, unexpired marker is detected
        // without consuming it.
        var existing = await _challengeStore
            .VerifyAndConsumeByTargetAsync(
                ChallengePurpose.TotpReplay,
                digest,
                tenantId: null,
                static (_, _) => _ProbeMismatchHashes,
                cancellationToken
            )
            .ConfigureAwait(false);

        if (
            existing.FailureReason
            is ChallengeVerifyFailureReason.InvalidSecret
                or ChallengeVerifyFailureReason.MaxAttemptsExceeded
        )
        {
            return false;
        }

        await _challengeStore
            .CreateAsync(
                new ChallengeStoreCreateRequest
                {
                    ChallengeId = Guid.CreateVersion7(),
                    TenantId = null,
                    Purpose = ChallengePurpose.TotpReplay,
                    Target = digest,
                    SubjectId = subjectId.Length <= ChallengeFieldLimits.SubjectIdMaxLength ? subjectId : null,
                    SecretHash = _StoredSentinelHash,
                    KeyId = "totp-replay",
                    TimeToLive = window,
                    MaxAttempts = int.MaxValue,
                    InvalidateExistingForTarget = true,
                },
                cancellationToken
            )
            .ConfigureAwait(false);

        return true;
    }
}

internal sealed class InMemoryTotpReplayGuard(
    TimeProvider timeProvider,
    IOptionsMonitor<IdentityVerifierOptions> optionsMonitor
) : ITotpReplayGuard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<IdentityVerifierOptions> _optionsMonitor = Argument.IsNotNull(optionsMonitor);

    public Task<bool> TryAcquireAsync(
        string subjectId,
        string code,
        TimeSpan window,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        Argument.IsNotNullOrWhiteSpace(code);
        Argument.IsPositive(window);
        cancellationToken.ThrowIfCancellationRequested();

        // Hash the code so plaintext TOTP codes are not held in memory dictionaries.
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{subjectId}|{code}")));
        var maxEntries = _optionsMonitor.CurrentValue.MaxInMemoryTotpReplayEntries;

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            if (_entries.TryGetValue(digest, out var expiresAt) && expiresAt > now)
            {
                return Task.FromResult(false);
            }

            if (_entries.Count >= maxEntries)
            {
                var expiredKeys = _entries.Where(kvp => kvp.Value <= now).Select(static kvp => kvp.Key).ToList();

                foreach (var key in expiredKeys)
                {
                    _entries.Remove(key);
                }

                if (_entries.Count >= maxEntries)
                {
                    var oldest = _entries.OrderBy(static kvp => kvp.Value).First().Key;
                    _entries.Remove(oldest);
                }
            }

            _entries[digest] = now + window;
            return Task.FromResult(true);
        }
    }
}
