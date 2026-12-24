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
    private readonly IChallengeStore _challengeStore = Argument.IsNotNull(challengeStore);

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

        // Derive a deterministic primary key from SHA-256(subject|code) so plaintext TOTP codes never reach the
        // database and concurrent verification requests serialize atomically on the store's primary key.
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"totp_replay|{subjectId}|{code}"));
        var digest = Convert.ToHexString(hash);
        var markerId = new Guid(hash.AsSpan(0, 16));

        if (markerId == Guid.Empty)
        {
            hash[0] = 1;
            markerId = new Guid(hash.AsSpan(0, 16));
        }

        var storedSubjectId = subjectId.Length <= ChallengeFieldLimits.SubjectIdMaxLength ? subjectId : null;

        return _challengeStore.TryAcquireReplayMarkerAsync(
            markerId,
            ChallengePurpose.TotpReplay,
            digest,
            storedSubjectId,
            window,
            cancellationToken
        );
    }
}

internal sealed class InMemoryTotpReplayGuard(
    TimeProvider timeProvider,
    IOptionsMonitor<IdentityVerifierOptions> optionsMonitor
) : ITotpReplayGuard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _entries = [with(StringComparer.Ordinal)];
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
