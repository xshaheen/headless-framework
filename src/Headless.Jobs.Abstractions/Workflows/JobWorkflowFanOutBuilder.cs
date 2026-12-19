// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Jobs;

/// <summary>
/// The handle <see cref="JobWorkflowNodeBuilder.FanOut"/> returns. Its only continuation is the join, which runs once
/// every branch has reached a terminal state; continue the chain from the handle <c>Join</c> returns.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowFanOutBuilder
{
    private readonly JobWorkflowNodeBuilder _fanOut;

    internal JobWorkflowFanOutBuilder(JobWorkflowNodeBuilder fanOut)
    {
        _fanOut = fanOut;
    }

    /// <summary>Attaches the join as the job whose request is <paramref name="payload"/>.</summary>
    /// <typeparam name="TRequest">The request payload type used to resolve the generated descriptor.</typeparam>
    /// <param name="payload">The request payload of the join.</param>
    /// <param name="policy">
    /// What the join does once every branch is done: <see cref="JoinPolicy.AllSucceeded"/> fails the join without
    /// running it when a branch did not succeed, and <see cref="JoinPolicy.AllCompleted"/> runs it whatever the outcomes.
    /// </param>
    /// <param name="options">Optional options for the join step.</param>
    /// <returns>The join's handle, so <c>Then</c> and <c>Catch</c> can continue after it.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="payload"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="policy"/> is not a defined value.</exception>
    /// <exception cref="InvalidOperationException">
    /// The fan-out already has a join, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Join<TRequest>(
        TRequest payload,
        JoinPolicy policy = JoinPolicy.AllSucceeded,
        JobOptions? options = null
    )
        where TRequest : notnull
    {
        Argument.IsNotNull(payload);

        return _fanOut.AddJoin(jobType: null, payload, typeof(TRequest), options, policy);
    }

    /// <summary>Attaches the join as a job that takes no arguments.</summary>
    /// <typeparam name="TJob">The <c>[Job]</c> class the join runs.</typeparam>
    /// <param name="policy">What the join does once every branch is done.</param>
    /// <param name="options">Optional options for the join step.</param>
    /// <returns>The join's handle, so <c>Then</c> and <c>Catch</c> can continue after it.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="policy"/> is not a defined value.</exception>
    /// <exception cref="InvalidOperationException">
    /// The fan-out already has a join, or the owning chain has already been built.
    /// </exception>
    public JobWorkflowNodeBuilder Join<TJob>(JoinPolicy policy = JoinPolicy.AllSucceeded, JobOptions? options = null)
        where TJob : IJob
    {
        return _fanOut.AddJoin(typeof(TJob), payload: null, payloadType: null, options, policy);
    }
}
