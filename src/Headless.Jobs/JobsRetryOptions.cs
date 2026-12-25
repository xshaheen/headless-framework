// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;

namespace Headless.Jobs;

/// <summary>Configures the notification a host receives when a job run fails terminally.</summary>
/// <remarks>
/// Retry behavior is not configured here. A job's failure policy decides which failures end the run at once and how
/// long a retry waits when the row stores no interval, and the row's <c>Retries</c> budget decides how many retries
/// remain. No host-wide setting caps or overrides either.
/// </remarks>
[PublicAPI]
public sealed class JobsRetryOptions
{
    /// <summary>
    /// Gets or sets the callback invoked at most once after each owned atomic transition of a run to <c>Failed</c>: the
    /// retry budget ran out, a fail rule matched, the stored argument could not be deserialized, cancellation the
    /// executor does not own ended the run, or crash recovery found the budget already consumed. It is not invoked
    /// when the handler ends its own run with a <see cref="TerminateExecutionException"/>, or when another node already
    /// wrote the terminal status.
    /// </summary>
    /// <remarks>
    /// The transition commits first. A process that dies before the callback never invokes it, and nothing replays it:
    /// treat it as a notification, and the stored <c>Failed</c> run as the record.
    /// </remarks>
    public Func<JobExhaustedContext, CancellationToken, Task>? OnExhausted { get; set; }

    /// <summary>
    /// Gets or sets the maximum duration of the <see cref="OnExhausted"/> callback and of each
    /// <c>IJobExceptionHandler</c> invocation. Defaults to 30 seconds. The bound waits real time on the system clock,
    /// not the registered <see cref="TimeProvider"/>, so a hung callback is cut off even when that clock never advances.
    /// </summary>
    public TimeSpan OnExhaustedTimeout { get; set; } = TimeSpan.FromSeconds(30);
}

/// <summary>Jobs-owned context supplied to the exhausted callback.</summary>
/// <param name="JobId">Stable job identity.</param>
/// <param name="FunctionName">Registered function or handler identity.</param>
/// <param name="JobType">The durable job type.</param>
/// <param name="Exception">The exception that ended the run.</param>
/// <param name="RetryCount">The durable retry count consumed.</param>
/// <param name="ServiceProvider">The fresh callback scope.</param>
[PublicAPI]
public sealed record JobExhaustedContext(
    Guid JobId,
    string FunctionName,
    JobType JobType,
    Exception Exception,
    int RetryCount,
    IServiceProvider ServiceProvider
);

internal sealed class JobsRetryOptionsValidator : AbstractValidator<JobsRetryOptions>
{
    public JobsRetryOptionsValidator()
    {
        RuleFor(x => x.OnExhaustedTimeout).GreaterThan(TimeSpan.Zero).LessThanOrEqualTo(TimeSpan.FromHours(1));
    }
}
