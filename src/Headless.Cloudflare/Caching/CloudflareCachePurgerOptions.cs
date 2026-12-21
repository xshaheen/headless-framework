// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Cloudflare;

/// <summary>Options of the cache purger of one Cloudflare zone.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class CloudflareCachePurgerOptions
{
    /// <summary>
    /// The canonical configuration section path for Cloudflare cache purge options (<c>Headless:Cloudflare:CachePurge</c>).
    /// Default zone registrations bind this section; named zone registrations bind
    /// <c>Headless:Cloudflare:CachePurge:{name}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Cloudflare:CachePurge";

    /// <summary>Gets or sets the zone ID: the 32 lowercase hex characters on the zone's Overview page.</summary>
    public string ZoneId { get; set; } = "";

    /// <summary>
    /// Gets or sets the API token sent as a Bearer token. Give it the <c>Zone &gt; Cache Purge &gt; Purge</c>
    /// permission on this zone only, and load it from a secret store, never from a committed file.
    /// </summary>
    public string ApiToken { get; set; } = "";

    /// <summary>
    /// Gets or sets the base URL of the Cloudflare API. Defaults to <c>https://api.cloudflare.com/client/v4/</c>; must
    /// be <c>https</c>, or <c>http</c> on a loopback host for a local stub.
    /// </summary>
    public string ApiBaseUrl { get; set; } = CloudflareDefaults.ApiBaseUrl;
}

internal sealed class CloudflareCachePurgerOptionsValidator : AbstractValidator<CloudflareCachePurgerOptions>
{
    public CloudflareCachePurgerOptionsValidator()
    {
        RuleFor(x => x.ZoneId)
            .NotEmpty()
            .Must(static zoneId => zoneId is { Length: 32 } && zoneId.All(char.IsAsciiHexDigitLower))
            .WithMessage("'{PropertyName}' must be the 32 lowercase hex characters of a Cloudflare zone ID.");

        RuleFor(x => x.ApiToken)
            .NotEmpty()
            .Must(static token => token?.Any(char.IsWhiteSpace) != true)
            .WithMessage("'{PropertyName}' must not contain white space.");

        RuleFor(x => x.ApiBaseUrl).NotEmpty().HttpsOrLoopbackHttpUrl();
    }
}
