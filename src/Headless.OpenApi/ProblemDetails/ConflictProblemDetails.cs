// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 409 Conflict responses.
/// </summary>
public sealed class ConflictProblemDetails : HeadlessProblemDetails
{
    /// <summary>The broken rule, identified by a stable code and a human-readable message.</summary>
    public required ProblemDetailsError Error { get; init; }
}
