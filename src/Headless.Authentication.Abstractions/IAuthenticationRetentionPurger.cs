// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Authentication;

#pragma warning disable MA0048 // Companion result record lives beside IAuthenticationRetentionPurger.

/// <summary>
/// Drains expired and past-retention authentication sessions and verification challenges in bounded batches using the
/// configured <c>SessionOptions.Retention</c> and <c>ChallengeOptions.Retention</c> bounds.
/// </summary>
[PublicAPI]
public interface IAuthenticationRetentionPurger
{
    /// <summary>
    /// Purges expired and past-retention sessions across bounded batches until drained or capped by
    /// <c>SessionOptions.Retention</c>. Returns <see cref="AuthenticationRetentionResult.Empty"/> when sessions are
    /// not enabled on this host.
    /// </summary>
    /// <param name="cancellationToken">Cancels the retention pass.</param>
    /// <returns>Counts of deleted sessions, batches executed, and whether more eligible rows remain.</returns>
    ValueTask<AuthenticationRetentionResult> PurgeSessionsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Purges expired, consumed, and revoked challenges across bounded batches until drained or capped by
    /// <c>ChallengeOptions.Retention</c>. Returns <see cref="AuthenticationRetentionResult.Empty"/> when challenges are
    /// not enabled on this host.
    /// </summary>
    /// <param name="cancellationToken">Cancels the retention pass.</param>
    /// <returns>Counts of deleted challenges, batches executed, and whether more eligible rows remain.</returns>
    ValueTask<AuthenticationRetentionResult> PurgeChallengesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Summary returned by an <see cref="IAuthenticationRetentionPurger"/> pass.</summary>
[PublicAPI]
public sealed record AuthenticationRetentionResult
{
    /// <summary>An empty pass result representing zero deletions and no remaining work.</summary>
    public static AuthenticationRetentionResult Empty { get; } =
        new()
        {
            DeletedCount = 0,
            BatchesExecuted = 0,
            HasMore = false,
        };

    /// <summary>Gets the total number of rows deleted by this pass.</summary>
    public required int DeletedCount { get; init; }

    /// <summary>Gets the number of bounded delete batches executed during this pass.</summary>
    public required int BatchesExecuted { get; init; }

    /// <summary>Gets whether more eligible rows may remain for a subsequent pass.</summary>
    public required bool HasMore { get; init; }
}
