// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 401 Unauthorized responses.
/// </summary>
public sealed class UnauthorizedProblemDetails : HeadlessProblemDetails
{
    /// <summary>The stable error identifying why authentication failed.</summary>
    public required ProblemDetailsError Error { get; init; }
}
