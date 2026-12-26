// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 400 Bad Request responses.
/// </summary>
public sealed class BadRequestProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable error identifying why the request was rejected, when one was supplied.</summary>
    public ProblemDetailsError? Error { get; init; }
}
