// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;

namespace Headless.OpenApi;

/// <summary>
/// Problem details schema for 404 Entity Not Found responses.
/// </summary>
/// <remarks>
/// Entity/key details are intentionally omitted to prevent information disclosure (OWASP A01:2021).
/// </remarks>
public sealed class EntityNotFoundProblemDetails : HeadlessProblemDetails
{
    /// <summary>
    /// The stable error identifying what was not found, <c>g:not_found</c> unless the failure named its own. It never
    /// carries the entity key, per the disclosure note above.
    /// </summary>
    public required ProblemDetailsError Error { get; init; }
}
