// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Jobs;

/// <summary>Ordering constants for Jobs middleware. Lower values run first.</summary>
public static class JobMiddlewarePriority
{
    /// <summary>
    /// Runs before the default middleware position. The framework culture propagation and restoration middlewares
    /// register here.
    /// </summary>
    public const int Early = -1000;

    /// <summary>
    /// Position of the framework tenancy middleware. Ties with <see cref="Early"/> (where the framework culture
    /// middleware registers), and any tie resolves deterministically by ordinal middleware identity
    /// (<c>{assembly}:{fully-qualified-type}</c>). Relative order against consumer <see cref="Early"/> middleware is
    /// not contractual.
    /// </summary>
    public const int Tenancy = -1000;

    /// <summary>The default middleware position.</summary>
    public const int Default = 0;

    /// <summary>Runs after the default middleware position.</summary>
    public const int Late = 1000;
}

/// <summary>Declares schedule middleware globally, for one job by identity, or on a <c>[Job]</c> class.</summary>
/// <remarks>
/// The generated module registers <typeparamref name="TMiddleware"/> as scoped when it belongs to the same project and that
/// lifetime is safe for it. Otherwise register it in DI.
/// </remarks>
/// <typeparam name="TMiddleware">The middleware type, resolved as itself from the service scope.</typeparam>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = true)]
public sealed class JobScheduleMiddlewareAttribute<TMiddleware> : Attribute
    where TMiddleware : IJobScheduleMiddleware
{
    /// <summary>
    /// Targets one job by identity, declared in this assembly or a referenced one. Omit for global assembly
    /// middleware or class-level middleware, whose target is the <c>[Job]</c> class it decorates.
    /// </summary>
    public string? Function { get; init; }

    /// <summary>Ordering priority; equal priorities are ordered by stable middleware identity.</summary>
    public int Priority { get; init; }
}

/// <summary>Declares execute middleware globally, for one job by identity, or on a <c>[Job]</c> class.</summary>
/// <remarks>
/// The generated module registers <typeparamref name="TMiddleware"/> as scoped when it belongs to the same project and that
/// lifetime is safe for it. Otherwise register it in DI.
/// </remarks>
/// <typeparam name="TMiddleware">The middleware type, resolved as itself from the service scope.</typeparam>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = true)]
public sealed class JobExecuteMiddlewareAttribute<TMiddleware> : Attribute
    where TMiddleware : IJobExecuteMiddleware
{
    /// <summary>
    /// Targets one job by identity, declared in this assembly or a referenced one. Omit for global assembly
    /// middleware or class-level middleware, whose target is the <c>[Job]</c> class it decorates.
    /// </summary>
    public string? Function { get; init; }

    /// <summary>Ordering priority; equal priorities are ordered by stable middleware identity.</summary>
    public int Priority { get; init; }
}

/// <summary>Continuation for schedule middleware.</summary>
public delegate Task JobScheduleNext(CancellationToken cancellationToken = default);

/// <summary>Continuation for execute middleware. It returns the outcome of the rest of the pipeline.</summary>
public delegate Task<Result> JobExecuteNext(CancellationToken cancellationToken = default);

/// <summary>Generated callback for one schedule middleware declaration.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public delegate Task JobScheduleMiddlewareDispatch(
    JobScheduleContext context,
    JobScheduleNext next,
    CancellationToken cancellationToken
);

/// <summary>Generated callback for one execute middleware declaration.</summary>
[System.ComponentModel.EditorBrowsable(System.ComponentModel.EditorBrowsableState.Never)]
public delegate Task<Result> JobExecuteMiddlewareDispatch(
    JobExecuteContext context,
    JobExecuteNext next,
    CancellationToken cancellationToken
);

/// <summary>Middleware invoked once for every submitted scheduling entity.</summary>
public interface IJobScheduleMiddleware
{
    /// <summary>Invokes this middleware and, when accepted, the next pipeline component.</summary>
    Task InvokeAsync(JobScheduleContext context, JobScheduleNext next, CancellationToken cancellationToken = default);
}

/// <summary>Middleware invoked once for every handler execution attempt.</summary>
public interface IJobExecuteMiddleware
{
    /// <summary>Invokes this middleware and, when accepted, the next pipeline component.</summary>
    /// <returns>
    /// The outcome of the attempt, usually the one <paramref name="next"/> returned. What the outermost middleware
    /// returns decides the run, so a middleware can turn an error into a success and back.
    /// </returns>
    Task<Result> InvokeAsync(
        JobExecuteContext context,
        JobExecuteNext next,
        CancellationToken cancellationToken = default
    );
}

/// <summary>Mutable scheduling state exposed to schedule middleware.</summary>
public sealed class JobScheduleContext(JobFunctionDescriptor descriptor, BaseJobEntity job, IServiceProvider services)
{
    /// <summary>The resolved immutable descriptor for the submitted job.</summary>
    public JobFunctionDescriptor Descriptor { get; } = descriptor;

    /// <summary>The time or cron entity that will be validated and persisted after the pipeline completes.</summary>
    public BaseJobEntity Job { get; } = job;

    /// <summary>The bounded scheduling-invocation service provider.</summary>
    public IServiceProvider Services { get; } = services;
}

/// <summary>Per-attempt execution state exposed to execute middleware.</summary>
public sealed class JobExecuteContext(
    JobFunctionDescriptor descriptor,
    JobExecutionState execution,
    JobContext functionContext,
    int attempt,
    IServiceProvider services
)
{
    /// <summary>The resolved immutable descriptor for the executing job.</summary>
    public JobFunctionDescriptor Descriptor { get; } = descriptor;

    /// <summary>The mutable execution state owned by the existing execution flow.</summary>
    public JobExecutionState Execution { get; } = execution;

    /// <summary>The existing handler context for this attempt.</summary>
    public JobContext FunctionContext { get; } = functionContext;

    /// <summary>Zero-based retry attempt number.</summary>
    public int Attempt { get; } = attempt;

    /// <summary>The bounded attempt service provider.</summary>
    public IServiceProvider Services { get; } = services;
}
