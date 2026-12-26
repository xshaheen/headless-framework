// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Reliability;

/// <summary>
/// The policy of a handler that must not retry: it gets one attempt, and its first failure is terminal. Name it to state
/// that on purpose, because a job with no failure policy stops the start.
/// </summary>
/// <remarks>
/// Use it for work whose next schedule repeats it, such as a recurring sweep, or whose side effect must not run twice.
/// It decides only what follows a failure: a run whose node died is governed by the job's node-death policy.
/// </remarks>
/// <example>
/// <code>
/// [Job("reports.sweep", Cron = "0 */15 * * * *", FailurePolicy = typeof(NoRetryFailurePolicy))]
/// </code>
/// </example>
[PublicAPI]
public sealed class NoRetryFailurePolicy : FailurePolicy
{
    /// <inheritdoc />
    protected override void Configure(FailurePolicyBuilder policy) { }
}
