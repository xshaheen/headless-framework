// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>Problem details schema for 412 Precondition Failed responses.</summary>
public sealed class PreconditionFailedProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable error identifying the precondition that failed.</summary>
    public required ProblemDetailsError Error { get; init; }
}
