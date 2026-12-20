// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.Identity;

#pragma warning disable MA0048 // Topic file: TOTP replay guard interface and default bounded implementation.

/// <summary>
/// Prevents replay of an accepted TOTP code inside its validity window. Replace the default process-local
/// implementation with a distributed store in multi-replica deployments.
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

internal sealed class InMemoryTotpReplayGuard(
    TimeProvider timeProvider,
    IOptions<IdentityVerifierOptions> optionsAccessor
) : ITotpReplayGuard
{
    private readonly Lock _gate = new();
    private readonly Dictionary<string, DateTimeOffset> _entries = new(StringComparer.Ordinal);
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IdentityVerifierOptions _options = Argument.IsNotNull(optionsAccessor).Value;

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

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            if (_entries.TryGetValue(digest, out var expiresAt) && expiresAt > now)
            {
                return Task.FromResult(false);
            }

            if (_entries.Count >= _options.MaxInMemoryTotpReplayEntries)
            {
                var expiredKeys = _entries.Where(kvp => kvp.Value <= now).Select(static kvp => kvp.Key).ToList();

                foreach (var key in expiredKeys)
                {
                    _entries.Remove(key);
                }

                if (_entries.Count >= _options.MaxInMemoryTotpReplayEntries)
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
