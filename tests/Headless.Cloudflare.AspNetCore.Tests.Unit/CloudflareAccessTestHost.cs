// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Headless.Cloudflare;
using Headless.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Tests;

/// <summary>
/// A test host with the Cloudflare Access scheme and no Cloudflare proxy, a stub certificate endpoint, and a fake clock
/// far from today, so a stray wall-clock read fails every token.
/// </summary>
internal static class CloudflareAccessTestHost
{
    public const string TeamDomain = "myteam.cloudflareaccess.com";
    public const string Issuer = "https://" + TeamDomain;
    public const string Audience = "4714c1358e65fe4b408ad6d432a5f878f08194bdb4752441fd56faefa9b2b6f2";
    public const string CertsUrl = Issuer + "/cdn-cgi/access/certs";
    public const string MePath = "/me";

    public static FakeTimeProvider NewTime() => new(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero));

    public static async Task<WebApplication> StartAsync(
        HttpMessageHandler certs,
        TimeProvider time,
        Action<CloudflareAccessOptions>? configure = null,
        Action<WebApplicationBuilder>? register = null,
        CancellationToken cancellationToken = default
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(time);

        if (register is null)
        {
            builder
                .Services.AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
                .AddCloudflareAccess(options =>
                {
                    options.TeamDomain = TeamDomain;
                    options.AllowedAudiences = [Audience];
                    configure?.Invoke(options);
                });
        }
        else
        {
            register(builder);
        }

        builder.Services.AddAuthorization();
        UseStubCertificates(builder.Services, certs);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet(MePath, static (ClaimsPrincipal user) => Results.Json(Identity.From(user))).RequireAuthorization();

        try
        {
            await app.StartAsync(cancellationToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    /// <summary>
    /// Answers every outgoing request through <paramref name="certs"/>, with the resilience handlers removed so a
    /// failing endpoint fails at once instead of after real retry delays.
    /// </summary>
    public static void UseStubCertificates(IServiceCollection services, HttpMessageHandler certs)
    {
        services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(handlers =>
            {
                handlers.AdditionalHandlers.Clear();
                handlers.PrimaryHandler = certs;
            })
        );
    }

    public static async Task<HttpResponseMessage> GetMeAsync(
        this WebApplication app,
        string? token,
        CancellationToken cancellationToken,
        string? cookie = null
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MePath);

        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(CloudflareAccessDefaults.HeaderName, token);
        }

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", $"{CloudflareAccessDefaults.CookieName}={cookie}");
        }

        using var client = app.GetTestClient();

        return await client.SendAsync(request, cancellationToken);
    }

    public static async Task<Identity> ReadIdentityAsync(
        this HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        return (await response.Content.ReadFromJsonAsync<Identity>(cancellationToken))!;
    }

    public static HttpResponseMessage Keys(params AccessSigningKey[] keys)
    {
        var body = JsonSerializer.Serialize(new { keys = keys.Select(static key => key.Jwk).ToArray() });

        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>The identity <c>/me</c> echoes.</summary>
    internal sealed record Identity(
        string? Name,
        string? NameIdentifier,
        string? Email,
        string? Country,
        string? IdentityType,
        string? AuthenticationType
    )
    {
        public static Identity From(ClaimsPrincipal user) =>
            new(
                user.Identity?.Name,
                user.FindFirstValue(ClaimTypes.NameIdentifier),
                user.FindFirstValue(ClaimTypes.Email),
                user.FindFirstValue(CloudflareAccessDefaults.CountryClaimType),
                user.FindFirstValue(CloudflareAccessDefaults.IdentityTypeClaimType),
                user.Identity?.AuthenticationType
            );
    }
}

/// <summary>A Cloudflare Access signing key: its private half signs test tokens, its public half is served as a JWK.</summary>
internal sealed class AccessSigningKey : IDisposable
{
    private readonly AsymmetricAlgorithm _algorithm;

    private AccessSigningKey(AsymmetricAlgorithm algorithm, SecurityKey key, string algorithmName, object jwk)
    {
        _algorithm = algorithm;
        Credentials = new SigningCredentials(key, algorithmName);
        Jwk = jwk;
    }

    public SigningCredentials Credentials { get; }

    public object Jwk { get; }

    public static AccessSigningKey Rsa(string keyId)
    {
        var rsa = RSA.Create(2048);
        var parameters = rsa.ExportParameters(includePrivateParameters: false);

        return new AccessSigningKey(
            rsa,
            new RsaSecurityKey(rsa) { KeyId = keyId },
            SecurityAlgorithms.RsaSha256,
            new
            {
                kty = "RSA",
                kid = keyId,
                use = "sig",
                alg = "RS256",
                n = Base64UrlEncoder.Encode(parameters.Modulus),
                e = Base64UrlEncoder.Encode(parameters.Exponent),
            }
        );
    }

    public static AccessSigningKey Ecdsa(string keyId)
    {
        var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = ecdsa.ExportParameters(includePrivateParameters: false);

        return new AccessSigningKey(
            ecdsa,
            new ECDsaSecurityKey(ecdsa) { KeyId = keyId },
            SecurityAlgorithms.EcdsaSha256,
            new
            {
                kty = "EC",
                kid = keyId,
                use = "sig",
                alg = "ES256",
                crv = "P-256",
                x = Base64UrlEncoder.Encode(parameters.Q.X),
                y = Base64UrlEncoder.Encode(parameters.Q.Y),
            }
        );
    }

    public void Dispose() => _algorithm.Dispose();
}

/// <summary>What a test token says; each default is what Cloudflare Access issues for a person.</summary>
internal sealed record AccessToken
{
    private static readonly JsonWebTokenHandler _Handler = new() { SetDefaultTimesOnTokenCreation = false };

    public string? Issuer { get; init; } = CloudflareAccessTestHost.Issuer;

    public string? Audience { get; init; } = CloudflareAccessTestHost.Audience;

    public string? Subject { get; init; } = "7335d417-61da-459d-899c-0a01c76a2f94";

    public string? Email { get; init; } = "ops@example.com";

    public string? Country { get; init; } = "EG";

    public string? Type { get; init; } = "app";

    public string? CommonName { get; init; }

    public TimeSpan Lifetime { get; init; } = TimeSpan.FromHours(1);

    public TimeSpan? NotBeforeOffset { get; init; }

    public DateTime? ExpiresOverride { get; init; }

    public static AccessToken ServiceToken { get; } =
        new()
        {
            Subject = "",
            Email = null,
            Country = null,
            CommonName = "ci-bot.access",
        };

    /// <summary>Signs the token with <paramref name="credentials"/>, its times read from <paramref name="time"/>.</summary>
    public string Sign(SigningCredentials credentials, TimeProvider time)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var expires = ExpiresOverride ?? (now + Lifetime);
        // An already-expired token was issued before it expired; IdentityModel refuses a not-before after the expiry.
        var issuedAt = expires > now ? now : expires - TimeSpan.FromHours(1);
        var notBefore = NotBeforeOffset is { } offset ? now + offset : issuedAt;

        return _Handler.CreateToken(
            new SecurityTokenDescriptor
            {
                Issuer = Issuer,
                Audience = Audience,
                IssuedAt = issuedAt,
                NotBefore = notBefore,
                Expires = expires,
                Claims = _Claims(),
                SigningCredentials = credentials,
            }
        );
    }

    /// <summary>An unsigned or raw-header JWS with custom <c>alg</c>, <c>kid</c>, and numeric <c>exp</c>/<c>nbf</c> claims.</summary>
    public string RawJws(string algorithm, string keyId, long expUnixSeconds, long? nbfUnixSeconds = null)
    {
        var claims = _Claims();
        claims["iss"] = Issuer!;
        claims["aud"] = Audience!;
        claims["exp"] = expUnixSeconds;

        if (nbfUnixSeconds is { } nbf)
        {
            claims["nbf"] = nbf;
        }

        return _Segment(
                new Dictionary<string, object>
                {
                    ["alg"] = algorithm,
                    ["typ"] = "JWT",
                    ["kid"] = keyId,
                }
            )
            + "."
            + _Segment(claims)
            + ".ZmFrZS1zaWduYXR1cmU";
    }

    /// <summary>An unsigned token (<c>alg: none</c>) naming <paramref name="keyId"/>, as a forger would send.</summary>
    public string Unsigned(string keyId, TimeProvider time)
    {
        var claims = _Claims();
        claims["iss"] = Issuer!;
        claims["aud"] = Audience!;
        claims["exp"] = (time.GetUtcNow() + Lifetime).ToUnixTimeSeconds();

        return _Segment(
                new Dictionary<string, object>
                {
                    ["alg"] = "none",
                    ["typ"] = "JWT",
                    ["kid"] = keyId,
                }
            )
            + "."
            + _Segment(claims)
            + ".";
    }

    private Dictionary<string, object> _Claims()
    {
        var claims = new Dictionary<string, object>(StringComparer.Ordinal);
        _Add(claims, "sub", Subject);
        _Add(claims, "email", Email);
        _Add(claims, "country", Country);
        _Add(claims, "type", Type);
        _Add(claims, "common_name", CommonName);

        return claims;
    }

    private static void _Add(Dictionary<string, object> claims, string name, string? value)
    {
        if (value is not null)
        {
            claims[name] = value;
        }
    }

    private static string _Segment(Dictionary<string, object> values) =>
        Base64UrlEncoder.Encode(JsonSerializer.Serialize(values));
}
