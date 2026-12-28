// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using FluentValidation;
using Headless.ConfigurationSchema;

namespace Headless.Cloudflare;

/// <summary>How <c>UseCloudflareProxy()</c> decides that a request came from Cloudflare, and what it does with one that did not.</summary>
/// <remarks>
/// A request is verified when its peer address is a Cloudflare edge address (or an
/// <see cref="AdditionalTrustedProxies"/> entry, or loopback under <see cref="TrustLoopbackProxy"/>) and, when
/// <see cref="OriginSecrets"/> are set, it also carries one of them in <see cref="OriginSecretHeader"/>. Only a verified
/// request's <c>CF-*</c> headers are read.
/// </remarks>
[ConfigurationSchema(SectionPath)]
public sealed class CloudflareProxyOptions
{
    /// <summary>The canonical configuration section path for Cloudflare proxy options (<c>Headless:Cloudflare:Proxy</c>).</summary>
    public const string SectionPath = "Headless:Cloudflare:Proxy";

    /// <summary>The paths Origin Lock lets through when <see cref="ExcludedPaths"/> is not set.</summary>
    public static readonly IReadOnlyList<string> DefaultExcludedPaths = ["/health", "/alive"];

    /// <summary>
    /// Whether to answer 403 to every request that is not verified (Origin Lock), except <see cref="ExcludedPaths"/>
    /// and peers in <see cref="BypassNetworks"/>. Defaults to <see langword="false"/>: an unverified request passes
    /// with its own peer address and no Cloudflare data.
    /// </summary>
    public bool RejectUnverifiedRequests { get; set; }

    /// <summary>
    /// The path prefixes Origin Lock lets through, matched by whole segments: <c>/health</c> matches <c>/health</c>
    /// and <c>/health/live</c>, not <c>/health-admin</c>. Each starts with <c>/</c>, and <c>/</c> alone is rejected.
    /// <see langword="null"/>, the default, means <see cref="DefaultExcludedPaths"/>; an empty list excludes nothing.
    /// </summary>
    public List<string>? ExcludedPaths { get; set; }

    /// <summary>
    /// The networks, in CIDR notation, whose requests Origin Lock lets through unverified, such as a load balancer's
    /// health probes. Their requests still carry no Cloudflare data. <c>0.0.0.0/0</c> and <c>::/0</c> are rejected.
    /// </summary>
    public List<string> BypassNetworks { get; set; } = [];

    /// <summary>
    /// The networks, in CIDR notation, of proxies trusted like a Cloudflare edge, such as a load balancer between
    /// Cloudflare and the app that keeps the Cloudflare headers. <c>0.0.0.0/0</c> and <c>::/0</c> are rejected.
    /// </summary>
    public List<string> AdditionalTrustedProxies { get; set; } = [];

    /// <summary>
    /// Whether a loopback peer is trusted like a Cloudflare edge, for a tunnel daemon (<c>cloudflared</c>) or a
    /// sidecar on the same host. Defaults to <see langword="false"/>.
    /// </summary>
    public bool TrustLoopbackProxy { get; set; }

    /// <summary>
    /// Whether to take the client address from <c>True-Client-IP</c> when a verified request has no
    /// <c>CF-Connecting-IP</c>. Defaults to <see langword="false"/>. Cloudflare adds it only with the Enterprise
    /// "True-Client-IP Header" setting on; turn this on only then, because otherwise the header is whatever the client
    /// sent.
    /// </summary>
    public bool TrustTrueClientIpHeader { get; set; }

    /// <summary>
    /// The request header a Cloudflare Transform Rule adds with one of <see cref="OriginSecrets"/>, such as
    /// <c>X-Origin-Secret</c>. Set it and <see cref="OriginSecrets"/> together, or neither. The middleware removes the
    /// header from every request, so later code never sees the secret.
    /// </summary>
    public string? OriginSecretHeader { get; set; }

    /// <summary>
    /// The secrets the Transform Rule may send, each at least 32 UTF-8 bytes. Any one of them verifies the request, so
    /// a rotation adds the new secret, moves the rule to it, and then removes the old one.
    /// </summary>
    public List<string> OriginSecrets { get; set; } = [];

    /// <summary>
    /// Whether to add <c>CfRay</c> and <c>CfColo</c> to every log entry written during a verified request. Defaults to
    /// <see langword="true"/>. Entries are enriched only when the host's logging enables enrichment.
    /// </summary>
    public bool EnableLogEnrichment { get; set; } = true;

    /// <summary>
    /// Whether a verified request with no <c>CorrelationId</c> request header logs its Ray ID as <c>CorrelationId</c>.
    /// Defaults to <see langword="false"/>.
    /// </summary>
    public bool UseRayIdAsCorrelationId { get; set; }

    internal IReadOnlyList<string> EffectiveExcludedPaths => ExcludedPaths ?? DefaultExcludedPaths;

    /// <summary>Parses a validated CIDR entry.</summary>
    internal static IPNetwork ParseNetwork(string cidr) => IPNetwork.Parse(cidr);

    /// <summary>
    /// Whether <paramref name="cidr"/> is a network address in CIDR notation: .NET masks host bits away silently, so
    /// <c>10.0.0.1/8</c> would otherwise widen a typo into the whole network.
    /// </summary>
    internal static bool IsNetwork(string? cidr)
    {
        if (cidr is null || !IPNetwork.TryParse(cidr, out var network))
        {
            return false;
        }

        var slash = cidr.IndexOf('/', StringComparison.Ordinal);

        return slash > 0
            && IPAddress.TryParse(cidr.AsSpan(0, slash), out var address)
            && address.Equals(network.BaseAddress)
            // An IPv4-mapped IPv6 network never matches: peers are compared in their IPv4 form.
            && !address.IsIPv4MappedToIPv6;
    }

    internal static bool IsCatchAll(string? cidr) =>
        cidr is not null
        && IPNetwork.TryParse(cidr, out var network)
        && network.PrefixLength == 0
        && network.BaseAddress.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6;
}

internal sealed class CloudflareProxyOptionsValidator : AbstractValidator<CloudflareProxyOptions>
{
    internal const int MinSecretBytes = 32;

    public CloudflareProxyOptionsValidator()
    {
        RuleFor(x => x.OriginSecrets).NotNull();

        RuleFor(x => x.OriginSecretHeader)
            .NotEmpty()
            .When(x => x.OriginSecrets is { Count: > 0 })
            .WithMessage("OriginSecretHeader is required when OriginSecrets are set.");

        RuleFor(x => x.OriginSecrets)
            .NotEmpty()
            .When(x => x.OriginSecretHeader is not null)
            .WithMessage("OriginSecrets are required when OriginSecretHeader is set.");

        RuleFor(x => x.OriginSecretHeader)
            .Must(header => !string.IsNullOrWhiteSpace(header))
            .When(x => x.OriginSecretHeader is not null)
            .WithMessage("OriginSecretHeader must not be empty or whitespace.");

        RuleForEach(x => x.OriginSecrets)
            .Must(secret => !string.IsNullOrWhiteSpace(secret))
            .WithMessage("An origin secret must not be empty or whitespace.")
            .Must(secret => secret is null || Encoding.UTF8.GetByteCount(secret) >= MinSecretBytes)
            .WithMessage($"An origin secret must be at least {MinSecretBytes} UTF-8 bytes.");

        RuleForEach(x => x.ExcludedPaths)
            .Must(_IsValidExcludedPath)
            .WithMessage(
                "An excluded path must start with '/', must not be '/' alone or end with '/', and must not contain '//', whitespace, '?', or '#'."
            );

        RuleFor(x => x.AdditionalTrustedProxies).NotNull();
        RuleFor(x => x.BypassNetworks).NotNull();

        _NetworkRules(RuleForEach(x => x.AdditionalTrustedProxies));
        _NetworkRules(RuleForEach(x => x.BypassNetworks));
    }

    private static bool _IsValidExcludedPath(string? path) =>
        path is ['/', _, ..]
        && !path.EndsWith('/', StringComparison.Ordinal)
        && !path.Contains("//", StringComparison.Ordinal)
        && path.IndexOfAny(['?', '#']) < 0
        && !path.Any(char.IsWhiteSpace);

    private static void _NetworkRules(IRuleBuilderInitialCollection<CloudflareProxyOptions, string> rule)
    {
        rule.Must(CloudflareProxyOptions.IsNetwork)
            .WithMessage("'{PropertyValue}' is not a network address in CIDR notation, such as 10.0.0.0/8.")
            .Must(cidr => !CloudflareProxyOptions.IsCatchAll(cidr))
            .WithMessage("'{PropertyValue}' matches every address; list the proxy's own networks.");
    }
}
