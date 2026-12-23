// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.AspNetCore.Http.Features;

namespace Headless.Api;

/// <summary>A query whose enum values are already spelled as member names.</summary>
internal interface IRewrittenQueryFeature : IQueryFeature
{
    /// <summary>
    /// The feature that holds the client's values, for the endpoint an error page re-executes;
    /// <see langword="null"/> when only the query string holds them.
    /// </summary>
    IQueryFeature? Original { get; }
}
