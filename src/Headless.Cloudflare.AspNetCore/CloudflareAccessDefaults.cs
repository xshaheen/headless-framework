// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Cloudflare;

/// <summary>The scheme name, credential locations, and claims of the Cloudflare Access authentication scheme.</summary>
[PublicAPI]
public static class CloudflareAccessDefaults
{
    /// <summary>The scheme name <c>AddCloudflareAccess</c> registers when the caller names none: <c>CloudflareAccess</c>.</summary>
    public const string AuthenticationScheme = "CloudflareAccess";

    /// <summary>The display name <c>AddCloudflareAccess</c> gives the scheme when the caller names none.</summary>
    public const string DisplayName = "Cloudflare Access";

    /// <summary>The request header Cloudflare's edge sends the signed Access token in: <c>Cf-Access-Jwt-Assertion</c>.</summary>
    public const string HeaderName = CloudflareHeaders.AccessJwtAssertion;

    /// <summary>
    /// The browser cookie that carries the Access token: <c>CF_Authorization</c>. The scheme reads it only under
    /// <see cref="CloudflareAccessOptions.AllowCookieFallback"/>.
    /// </summary>
    public const string CookieName = CloudflareHeaders.AccessAuthorizationCookie;

    /// <summary>
    /// The claim that says who the token was issued to: <see cref="UserIdentityType"/> or
    /// <see cref="ServiceTokenIdentityType"/>. Require it in a policy that only people may pass.
    /// </summary>
    public const string IdentityTypeClaimType = "identity_type";

    /// <summary>The claim that carries the two-letter country Cloudflare saw the user sign in from, when the token has one.</summary>
    public const string CountryClaimType = "country";

    /// <summary>The <see cref="IdentityTypeClaimType"/> value of a person who signed in through an identity provider.</summary>
    public const string UserIdentityType = "user";

    /// <summary>The <see cref="IdentityTypeClaimType"/> value of an Access service token, a machine credential.</summary>
    public const string ServiceTokenIdentityType = "service_token";
}
