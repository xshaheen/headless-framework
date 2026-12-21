// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Cloudflare;

/// <summary>
/// Configures where <see cref="ICloudflareIpRangeProvider"/> gets its ranges. By default it serves only the ranges
/// compiled into the package and makes no network call; <see cref="EnableBackgroundRefresh"/> opts into fetching
/// Cloudflare's <c>/client/v4/ips</c> list in the background.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class CloudflareIpRangeOptions
{
    /// <summary>The canonical configuration section path for Cloudflare IP range options (<c>Headless:Cloudflare:IpRanges</c>).</summary>
    public const string SectionPath = "Headless:Cloudflare:IpRanges";

    /// <summary>
    /// Whether a background service fetches Cloudflare's current ranges after the host starts and then every
    /// <see cref="RefreshInterval"/>. Defaults to <see langword="false"/>: offline tests, purge-only workers, and
    /// origins reached through <c>cloudflared</c> never call the internet. A host with no egress keeps the default.
    /// </summary>
    public bool EnableBackgroundRefresh { get; set; }

    /// <summary>
    /// The base URL of Cloudflare's API; the ranges are read from <c>ips</c> under it. External endpoints require
    /// HTTPS; HTTP is accepted only for loopback test servers. Defaults to <c>https://api.cloudflare.com/client/v4/</c>.
    /// </summary>
    public string ApiBaseUrl { get; set; } = CloudflareDefaults.ApiBaseUrl;

    /// <summary>
    /// How long to wait after a successful refresh before the next one. Defaults to 24 hours. Must be between 1 hour
    /// and 30 days.
    /// </summary>
    public TimeSpan RefreshInterval { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// How long to wait after a failed or rejected refresh before trying again; the last good ranges stay in use
    /// meanwhile. Defaults to 15 minutes. Must be between 1 minute and 7 days.
    /// </summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Whether to also trust the JD Cloud partner network ranges (<c>jdcloud_cidrs</c>), which serve Cloudflare's
    /// China Network. Defaults to <see langword="false"/>. Takes effect only with <see cref="EnableBackgroundRefresh"/>,
    /// because the compiled-in snapshot never includes them.
    /// </summary>
    public bool IncludeJdCloudRanges { get; set; }
}

internal sealed class CloudflareIpRangeOptionsValidator : AbstractValidator<CloudflareIpRangeOptions>
{
    public CloudflareIpRangeOptionsValidator()
    {
        RuleFor(x => x.ApiBaseUrl).NotEmpty().HttpsOrLoopbackHttpUrl();
        RuleFor(x => x.RefreshInterval).InclusiveBetween(TimeSpan.FromHours(1), TimeSpan.FromDays(30));
        RuleFor(x => x.RetryDelay).InclusiveBetween(TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
    }
}
