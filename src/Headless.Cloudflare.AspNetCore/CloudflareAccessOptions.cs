// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using FluentValidation;
using Headless.ConfigurationSchema;
using Microsoft.AspNetCore.Authentication;

namespace Headless.Cloudflare;

/// <summary>
/// Configures the Cloudflare Access authentication scheme: which Cloudflare Zero Trust team issues the tokens, which
/// Access applications they must be issued for, and where the scheme may read them.
/// </summary>
/// <remarks>
/// A request authenticates when its <c>Cf-Access-Jwt-Assertion</c> token is signed by one of the team's current keys
/// (<c>RS256</c> or <c>ES256</c>), was issued by <c>https://{TeamDomain}</c> for one of
/// <see cref="AllowedAudiences"/>, has not expired, and is an application token (<c>type</c> is <c>app</c>).
/// </remarks>
[PublicAPI]
[ConfigurationSchema(SectionPath, AllowNamedSections = true)]
public sealed class CloudflareAccessOptions : AuthenticationSchemeOptions
{
    /// <summary>
    /// The canonical configuration section path for Cloudflare Access authentication options
    /// (<c>Headless:Cloudflare:Access</c>). Default scheme registrations bind this section; named scheme registrations
    /// bind <c>Headless:Cloudflare:Access:{authenticationScheme}</c>.
    /// </summary>
    public const string SectionPath = "Headless:Cloudflare:Access";

    /// <summary>The default <see cref="MaxTokenLength"/>: 16,384 characters.</summary>
    public const int DefaultMaxTokenLength = 16 * 1024;

    /// <summary>The default <see cref="JwksAutomaticRefreshInterval"/>: 12 hours.</summary>
    public static readonly TimeSpan DefaultJwksAutomaticRefreshInterval = TimeSpan.FromHours(12);

    /// <summary>The default <see cref="JwksRefreshCooldown"/>: 30 seconds.</summary>
    public static readonly TimeSpan DefaultJwksRefreshCooldown = TimeSpan.FromSeconds(30);

    /// <summary>The default <see cref="ClockSkew"/>: 2 minutes.</summary>
    public static readonly TimeSpan DefaultClockSkew = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Gets or sets the team domain of the Cloudflare Zero Trust organization, a lower-case host name such as
    /// <c>myteam.cloudflareaccess.com</c>, without a scheme, port, or path. Tokens must be issued by
    /// <c>https://{TeamDomain}</c>. Required.
    /// </summary>
    public string TeamDomain { get; set; } = "";

    /// <summary>
    /// Gets or sets the Application Audience (AUD) tags of the Access applications whose tokens this scheme accepts,
    /// from each application's Overview page. A token must carry at least one of them. At least one is required.
    /// </summary>
    public List<string> AllowedAudiences { get; set; } = [];

    /// <summary>
    /// Gets or sets whether to read the token from the <c>CF_Authorization</c> cookie when the request has no
    /// <c>Cf-Access-Jwt-Assertion</c> header. Defaults to <see langword="false"/>: Cloudflare's edge always sends the
    /// header, so only a request that bypassed the edge needs the cookie.
    /// </summary>
    /// <remarks>
    /// Turning this off does not stop cross-site request forgery: the edge copies a browser's
    /// <c>CF_Authorization</c> cookie into the header on every request, a cross-site one included. Protect
    /// browser-reachable state-changing endpoints with antiforgery tokens or a <c>Sec-Fetch-Site</c> check either way.
    /// </remarks>
    public bool AllowCookieFallback { get; set; }

    /// <summary>
    /// Gets or sets whether a service token (a machine credential whose token has an empty <c>sub</c> and a
    /// <c>common_name</c>) authenticates. Defaults to <see langword="false"/>, so a policy written for people never
    /// admits a machine by accident. A service token authenticates with
    /// <see cref="CloudflareAccessDefaults.IdentityTypeClaimType"/> set to
    /// <see cref="CloudflareAccessDefaults.ServiceTokenIdentityType"/>.
    /// </summary>
    public bool AllowServiceTokens { get; set; }

    /// <summary>
    /// Gets or sets the longest token, in characters, the scheme reads. A longer one fails before it is parsed.
    /// Defaults to <see cref="DefaultMaxTokenLength"/>; at most 262,144.
    /// </summary>
    public int MaxTokenLength { get; set; } = DefaultMaxTokenLength;

    /// <summary>
    /// Gets or sets the URL of the team's signing keys. When <see langword="null"/>, the default, the scheme reads
    /// <c>https://{TeamDomain}/cdn-cgi/access/certs</c>. Set it only to point a test at a stub; it must be
    /// <c>https</c>, or <c>http</c> on a loopback host.
    /// </summary>
    public string? MetadataAddress { get; set; }

    /// <summary>
    /// Gets or sets how long the scheme uses the signing keys it fetched before it fetches them again. A token signed
    /// with a key the scheme has not seen fetches them at once, so this only bounds how long a removed key is still
    /// trusted. Defaults to <see cref="DefaultJwksAutomaticRefreshInterval"/>; between 5 minutes and 30 days.
    /// </summary>
    public TimeSpan JwksAutomaticRefreshInterval { get; set; } = DefaultJwksAutomaticRefreshInterval;

    /// <summary>
    /// Gets or sets the shortest time between two fetches of the signing keys, successful or not, so a burst of tokens
    /// with unknown keys sends one request to Cloudflare, not one each. Defaults to
    /// <see cref="DefaultJwksRefreshCooldown"/>; between 1 second and 1 hour, and at most
    /// <see cref="JwksAutomaticRefreshInterval"/>.
    /// </summary>
    public TimeSpan JwksRefreshCooldown { get; set; } = DefaultJwksRefreshCooldown;

    /// <summary>
    /// Gets or sets how far the token's expiry may lag behind this host's clock. Defaults to
    /// <see cref="DefaultClockSkew"/>; at most 15 minutes.
    /// </summary>
    public TimeSpan ClockSkew { get; set; } = DefaultClockSkew;

    /// <summary>
    /// Gets or sets the claim type the identity's name is written as and read from: the user's email, or their
    /// <c>sub</c> when the token has no email, or the service token's <c>common_name</c>. Defaults to
    /// <see cref="ClaimTypes.Name"/>.
    /// </summary>
    public string NameClaimType { get; set; } = ClaimTypes.Name;

    /// <summary>
    /// Gets or sets the claim type <see cref="ClaimsPrincipal.IsInRole"/> reads. Access tokens carry no roles, so an
    /// application that maps roles adds them under this type, for example in an <c>IClaimsTransformation</c>.
    /// Defaults to <see cref="ClaimTypes.Role"/>.
    /// </summary>
    public string RoleClaimType { get; set; } = ClaimTypes.Role;

    /// <summary>The <c>iss</c> every accepted token carries.</summary>
    internal string Issuer => "https://" + TeamDomain;

    /// <summary>The URL the signing keys are fetched from.</summary>
    internal string EffectiveMetadataAddress => MetadataAddress ?? $"https://{TeamDomain}/cdn-cgi/access/certs";
}

internal sealed partial class CloudflareAccessOptionsValidator : AbstractValidator<CloudflareAccessOptions>
{
    internal const int MaxTokenLengthLimit = 256 * 1024;

    public CloudflareAccessOptionsValidator()
    {
        RuleFor(x => x.TeamDomain)
            .NotEmpty()
            .Must(_IsTeamDomain)
            .WithMessage(
                "TeamDomain must be a lower-case host name such as 'myteam.cloudflareaccess.com', with no scheme, port, path, user information, or IP address."
            );

        RuleFor(x => x.AllowedAudiences).NotEmpty().WithMessage("AllowedAudiences must list at least one AUD tag.");
        RuleForEach(x => x.AllowedAudiences)
            .Must(audience => !string.IsNullOrWhiteSpace(audience))
            .WithMessage("An AllowedAudiences entry must not be empty or whitespace.");

        RuleFor(x => x.MaxTokenLength).InclusiveBetween(1, MaxTokenLengthLimit);

        RuleFor(x => x.MetadataAddress!)
            .HttpsOrLoopbackHttpUrl()
            .When(x => x.MetadataAddress is not null)
            .WithMessage("MetadataAddress must be an https URL, or an http URL on a loopback host.");

        RuleFor(x => x.JwksAutomaticRefreshInterval).InclusiveBetween(TimeSpan.FromMinutes(5), TimeSpan.FromDays(30));
        RuleFor(x => x.JwksRefreshCooldown).InclusiveBetween(TimeSpan.FromSeconds(1), TimeSpan.FromHours(1));
        RuleFor(x => x.JwksRefreshCooldown)
            .LessThanOrEqualTo(x => x.JwksAutomaticRefreshInterval)
            .WithMessage("JwksRefreshCooldown must not exceed JwksAutomaticRefreshInterval.");
        RuleFor(x => x.ClockSkew).InclusiveBetween(TimeSpan.Zero, TimeSpan.FromMinutes(15));

        RuleFor(x => x.NameClaimType).NotEmpty();
        RuleFor(x => x.RoleClaimType).NotEmpty();
    }

    // The issuer is compared ordinally, and Cloudflare issues it in lower case, so an upper-case domain would reject
    // every token. A dotted-decimal value is an address, not a team domain, though it fits the label pattern. \z, not
    // $, so a trailing newline does not pass.
    private static bool _IsTeamDomain(string? domain) =>
        domain is not null && _HostNameRegex.IsMatch(domain) && !IPAddress.TryParse(domain, out _);

    [GeneratedRegex(
        @"\A(?=.{1,253}\z)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+\z",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: RegexPatterns.MatchTimeoutMilliseconds
    )]
    private static partial Regex _HostNameRegex { get; }
}
