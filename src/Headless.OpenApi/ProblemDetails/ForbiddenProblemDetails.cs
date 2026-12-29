// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 403 Forbidden responses.
/// </summary>
public sealed class ForbiddenProblemDetails : HeadlessProblemDetails
{
    /// <summary>
    /// The stable error identifying why access was denied: <c>g:forbidden</c> for a missing permission,
    /// <c>g:tenant_required</c> for a request that resolved no tenant, or the application's own.
    /// </summary>
    public required ProblemDetailsError Error { get; init; }
}
