// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Jobs;

/// <summary>A job that runs without arguments. Declare it with <see cref="JobAttribute"/> on the class.</summary>
/// <remarks>
/// The generated module constructs the class from each run's dependency-injection scope, so constructor parameters
/// resolve like any scoped service. Schedule it by its type, for example
/// <c>scheduler.EnqueueAsync&lt;CloseDay&gt;()</c>.
/// </remarks>
public interface IJob
{
    /// <summary>Runs one attempt of the job.</summary>
    /// <param name="context">Scheduling metadata and the cooperative-cancellation hook for this run.</param>
    /// <param name="cancellationToken">Signalled when the run is cancelled or the host shuts down.</param>
    /// <returns>
    /// <see cref="Result.Success"/>, or the error that ends the run. An <see cref="UnavailableError"/> or a
    /// <see cref="RateLimitedError"/> passes with time, so the job's failure policy retries it. Every other error is an
    /// answer that another attempt would repeat, so the run ends <see cref="JobStatus.Failed"/> without a retry. An
    /// exception follows the failure policy.
    /// </returns>
    ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken);
}

/// <summary>
/// A job that runs with a typed argument. Declare it with <see cref="JobAttribute"/> on the class.
/// </summary>
/// <typeparam name="TArgs">
/// The argument type. Each argument type belongs to exactly one job, so scheduling code addresses the job by its
/// argument alone, for example <c>scheduler.EnqueueAsync(new InvoiceArgs(id))</c>.
/// </typeparam>
public interface IJob<TArgs>
{
    /// <summary>Runs one attempt of the job.</summary>
    /// <param name="context">The deserialized argument, scheduling metadata, and cancellation hook for this run.</param>
    /// <param name="cancellationToken">Signalled when the run is cancelled or the host shuts down.</param>
    /// <returns>
    /// <see cref="Result.Success"/>, or the error that ends the run. An <see cref="UnavailableError"/> or a
    /// <see cref="RateLimitedError"/> passes with time, so the job's failure policy retries it. Every other error is an
    /// answer that another attempt would repeat, so the run ends <see cref="JobStatus.Failed"/> without a retry. An
    /// exception follows the failure policy.
    /// </returns>
    ValueTask<Result> ExecuteAsync(JobContext<TArgs> context, CancellationToken cancellationToken);
}
