// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.OpenApi;

/// <summary>Problem details schema for 412 Precondition Failed responses.</summary>
public sealed class PreconditionFailedProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable descriptor identifying the precondition that failed.</summary>
    public required ErrorDescriptor Error { get; init; }
}
