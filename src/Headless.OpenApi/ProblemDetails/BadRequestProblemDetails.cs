// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 400 Bad Request responses.
/// </summary>
public sealed class BadRequestProblemDetails : HeadlessProblemDetails
{
    /// <summary>Why the request was rejected, identified by a stable code and a human-readable message.</summary>
    public required ProblemDetailsError Error { get; init; }
}
