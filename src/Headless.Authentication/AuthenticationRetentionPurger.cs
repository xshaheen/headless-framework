// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Microsoft.Extensions.Options;

namespace Headless.Authentication;

#pragma warning disable MA0048 // Retention target adapters live beside AuthenticationRetentionPurger.

/// <summary>
/// Scoped retention purger driving bounded multi-batch drains over <see cref="ISessionManager"/> and
/// <see cref="IChallengeService"/>.
/// </summary>
internal sealed class AuthenticationRetentionPurger(
    TimeProvider timeProvider,
    ISessionManager? sessionManager = null,
    IChallengeService? challengeService = null,
    IOptionsMonitor<SessionOptions>? sessionOptions = null,
    IOptionsMonitor<ChallengeOptions>? challengeOptions = null
) : IAuthenticationRetentionPurger
{
    public async ValueTask<AuthenticationRetentionResult> PurgeSessionsAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (sessionManager is null || sessionOptions is null)
        {
            return AuthenticationRetentionResult.Empty;
        }

        var drain = await RetentionDrainRunner
            .RunAsync(
                sessionOptions.CurrentValue.Retention,
                (batchSize, ct) => new ValueTask<int>(sessionManager.PurgeExpiredAsync(batchSize, ct)),
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new AuthenticationRetentionResult
        {
            DeletedCount = drain.DeletedCount,
            BatchesExecuted = drain.BatchesExecuted,
            HasMore = drain.HasMore,
        };
    }

    public async ValueTask<AuthenticationRetentionResult> PurgeChallengesAsync(
        CancellationToken cancellationToken = default
    )
    {
        if (challengeService is null || challengeOptions is null)
        {
            return AuthenticationRetentionResult.Empty;
        }

        var drain = await RetentionDrainRunner
            .RunAsync(
                challengeOptions.CurrentValue.Retention,
                (batchSize, ct) => new ValueTask<int>(challengeService.PurgeExpiredAsync(batchSize, ct)),
                timeProvider,
                cancellationToken
            )
            .ConfigureAwait(false);

        return new AuthenticationRetentionResult
        {
            DeletedCount = drain.DeletedCount,
            BatchesExecuted = drain.BatchesExecuted,
            HasMore = drain.HasMore,
        };
    }
}

/// <summary>Registers session retention with <see cref="IRetentionRunner"/>.</summary>
internal sealed class SessionRetentionTarget(IAuthenticationRetentionPurger purger) : IRetentionTarget
{
    public const string TargetName = "authentication.sessions";

    public string Name => TargetName;

    public bool IsEnabled => true;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var result = await purger.PurgeSessionsAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionTargetResult
        {
            DeletedCount = result.DeletedCount,
            BatchesExecuted = result.BatchesExecuted,
            HasMore = result.HasMore,
        };
    }
}

/// <summary>Registers challenge retention with <see cref="IRetentionRunner"/>.</summary>
internal sealed class ChallengeRetentionTarget(IAuthenticationRetentionPurger purger) : IRetentionTarget
{
    public const string TargetName = "authentication.challenges";

    public string Name => TargetName;

    public bool IsEnabled => true;

    public async ValueTask<RetentionTargetResult> RunAsync(CancellationToken cancellationToken)
    {
        var result = await purger.PurgeChallengesAsync(cancellationToken).ConfigureAwait(false);
        return new RetentionTargetResult
        {
            DeletedCount = result.DeletedCount,
            BatchesExecuted = result.BatchesExecuted,
            HasMore = result.HasMore,
        };
    }
}
