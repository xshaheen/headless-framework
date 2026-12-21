// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Dashboard.Coordination;

/// <summary>
/// Configuration for Coordination-membership-based node discovery used by the Headless dashboard.
/// Controls the dashboard address this node publishes in its Coordination membership descriptor and the endpoint key
/// used to discover peer nodes.
/// </summary>
[PublicAPI]
[ConfigurationSchema(SectionPath)]
public sealed class CoordinationDiscoveryOptions
{
    /// <summary>The canonical configuration section path for Coordination discovery options (<c>Headless:Dashboard:Coordination</c>).</summary>
    public const string SectionPath = "Headless:Dashboard:Coordination";

    /// <summary>Default key in <c>NodeDescriptor.Endpoints</c> used to publish and read dashboard addresses.</summary>
    public const string DefaultEndpointKey = "headless.dashboard";

    /// <summary>
    /// Gets or sets the absolute <c>http</c> or <c>https</c> address at which peer nodes can reach this node's
    /// dashboard (for example, <c>https://node-a.internal:5001</c>).
    /// </summary>
    /// <remarks>
    /// Written to <c>NodeDescriptor.Endpoints</c> under <see cref="EndpointKey"/> when Coordination registers this
    /// node. Dashboard forwarding refuses an <c>http</c> peer unless <c>AllowInsecurePeers</c> is enabled.
    /// </remarks>
    public string AdvertisedAddress { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the key in <c>NodeDescriptor.Endpoints</c> under which this node publishes
    /// <see cref="AdvertisedAddress"/> and looks up peer dashboard addresses. Default: <c>headless.dashboard</c>.
    /// </summary>
    public string EndpointKey { get; set; } = DefaultEndpointKey;
}

internal sealed class CoordinationDiscoveryOptionsValidator : AbstractValidator<CoordinationDiscoveryOptions>
{
    public CoordinationDiscoveryOptionsValidator()
    {
        RuleFor(x => x.EndpointKey).NotEmpty();

        RuleFor(x => x.AdvertisedAddress)
            .NotEmpty()
            .Must(_BeValidHttpOrHttpsUri)
            .WithMessage(
                "AdvertisedAddress must be an absolute http or https URI with a host and no query or fragment."
            );
    }

    private static bool _BeValidHttpOrHttpsUri(string? value)
    {
        return Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (
                string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                || string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            )
            && !string.IsNullOrWhiteSpace(uri.Host)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment);
    }
}
