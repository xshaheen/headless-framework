// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>Problem details schema for 408 Request Timeout responses.</summary>
public sealed class RequestTimeoutProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable error identifying what timed out, when one was supplied.</summary>
    public ProblemDetailsError? Error { get; init; }
}
