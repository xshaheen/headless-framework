// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Jobs;

/// <summary>
/// Immutable static compensation declaration attached to a <see cref="JobWorkflowNode"/> at build time via
/// <c>CompensateWith</c>.
/// </summary>
[PublicAPI]
public sealed class JobWorkflowStaticCompensation
{
    internal JobWorkflowStaticCompensation(
        Type? jobType,
        object? payload,
        Type? payloadType,
        JobCompensationOptions? options
    )
    {
        JobType = jobType;
        Payload = payload;
        PayloadType = payloadType;
        Options = options;
    }

    /// <summary>The no-arg <c>[Job]</c> class for this undo, or <see langword="null"/> for a payload undo.</summary>
    public Type? JobType { get; }

    /// <summary>The captured undo request payload, or <see langword="null"/> for a no-arg undo.</summary>
    public object? Payload { get; }

    /// <summary>The compile-time type of <see cref="Payload"/>, or <see langword="null"/> for a no-arg undo.</summary>
    public Type? PayloadType { get; }

    /// <summary>Optional compensation overrides captured at build time.</summary>
    public JobCompensationOptions? Options { get; }
}
