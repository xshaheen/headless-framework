// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Captcha;

/// <summary>
/// Cloudflare's published Turnstile dummy keys, for development and automated tests. A dummy sitekey renders a widget
/// that always produces <see cref="DummyToken"/>; only a dummy secret accepts that token, and a production secret
/// rejects it.
/// </summary>
/// <remarks>
/// Never configure these in production: <see cref="AlwaysPassesSecret"/> passes validation for
/// <see cref="DummyToken"/>, which any client can obtain from a public dummy sitekey. Cloudflare documents the keys at
/// <c>https://developers.cloudflare.com/turnstile/troubleshooting/testing/</c>.
/// </remarks>
[PublicAPI]
public static class TurnstileTestKeys
{
    /// <summary>Sitekey for a visible widget that always passes.</summary>
    public const string AlwaysPassesVisibleSiteKey = "1x00000000000000000000AA";

    /// <summary>Sitekey for a visible widget that always blocks.</summary>
    public const string AlwaysBlocksVisibleSiteKey = "2x00000000000000000000AB";

    /// <summary>Sitekey for an invisible widget that always passes.</summary>
    public const string AlwaysPassesInvisibleSiteKey = "1x00000000000000000000BB";

    /// <summary>Sitekey for an invisible widget that always blocks.</summary>
    public const string AlwaysBlocksInvisibleSiteKey = "2x00000000000000000000BB";

    /// <summary>Sitekey for a visible widget that always shows an interactive challenge.</summary>
    public const string ForcesInteractiveChallengeSiteKey = "3x00000000000000000000FF";

    /// <summary>Secret that passes validation for <see cref="DummyToken"/>.</summary>
    public const string AlwaysPassesSecret = "1x0000000000000000000000000000000AA";

    /// <summary>Secret that rejects every token.</summary>
    public const string AlwaysFailsSecret = "2x0000000000000000000000000000000AA";

    /// <summary>Secret that reports every token as already spent (<c>timeout-or-duplicate</c>).</summary>
    public const string TokenAlreadySpentSecret = "3x0000000000000000000000000000000AA";

    /// <summary>The token every dummy sitekey produces.</summary>
    public const string DummyToken = "XXXX.DUMMY.TOKEN.XXXX";
}
