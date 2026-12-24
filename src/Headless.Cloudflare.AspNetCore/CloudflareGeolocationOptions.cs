// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;
using Headless.IpGeolocation;

namespace Headless.Cloudflare;

/// <summary>How <see cref="ICloudflareIpLocation"/> combines Cloudflare's visitor location with a registered <see cref="IIpGeolocator"/>.</summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class CloudflareGeolocationOptions
{
    /// <summary>The canonical configuration section path for Cloudflare geolocation options (<c>Headless:Cloudflare:Geolocation</c>).</summary>
    public const string SectionPath = "Headless:Cloudflare:Geolocation";

    /// <summary>
    /// When to also ask <see cref="IIpGeolocator"/>. Defaults to
    /// <see cref="CloudflareGeolocationFallbackMode.EnrichWithGeolocator"/>. With no <see cref="IIpGeolocator"/>
    /// registered, every mode reads Cloudflare alone.
    /// </summary>
    public CloudflareGeolocationFallbackMode FallbackMode { get; set; } =
        CloudflareGeolocationFallbackMode.EnrichWithGeolocator;
}

internal sealed class CloudflareGeolocationOptionsValidator : AbstractValidator<CloudflareGeolocationOptions>
{
    public CloudflareGeolocationOptionsValidator()
    {
        RuleFor(x => x.FallbackMode).IsInEnum();
    }
}
