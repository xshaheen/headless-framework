// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>Named CORS policy identifiers used by the Headless framework.</summary>
/// <remarks>
/// Reference these constants when registering CORS middleware (e.g. <c>app.UseCors(HeadlessCorsConstants.RestrictedCors)</c>)
/// and when calling <c>services.AddCors()</c> policy configuration, so policy names stay in sync
/// across the pipeline.
/// </remarks>
[PublicAPI]
public static class HeadlessCorsConstants
{
    /// <summary>
    /// Name of the default CORS policy, restricted to configured origins, origin templates, and an optional origin
    /// source. <c>AddHeadlessCors</c> in <c>Headless.Api</c> registers it when called without a policy name.
    /// </summary>
    public const string RestrictedCors = "_origins";

    /// <summary>
    /// Name of the development CORS policy that allows any origin and never allows credentials.
    /// <c>AddHeadlessAllowAnyCors</c> in <c>Headless.Api</c> registers it; startup fails outside Development
    /// unless the policy confirms <c>AllowAnyOriginOutsideDevelopment</c>.
    /// </summary>
    public const string AllowAnyCors = "_any_origins";
}

/// <summary>Response headers contributed by a registered feature to policies that expose framework headers.</summary>
internal sealed record CorsExposedHeaders(IReadOnlyList<string> Names);
