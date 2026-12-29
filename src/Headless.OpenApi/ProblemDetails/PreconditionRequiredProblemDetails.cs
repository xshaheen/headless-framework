// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>Problem details schema for 428 Precondition Required responses.</summary>
public sealed class PreconditionRequiredProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable error identifying the missing precondition.</summary>
    public required ProblemDetailsError Error { get; init; }
}
