// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Headless.Cloudflare;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Microsoft.IdentityModel.Tokens;

namespace Tests;

public sealed class CloudflareAccessAuthenticationTests : TestBase
{
    private static readonly TimeSpan _PastCooldown =
        CloudflareAccessOptions.DefaultJwksRefreshCooldown + TimeSpan.FromSeconds(1);

    private readonly FakeTimeProvider _time = CloudflareAccessTestHost.NewTime();
    private readonly AccessSigningKey _rsa = AccessSigningKey.Rsa("rsa-1");
    private readonly AccessSigningKey _ecdsa = AccessSigningKey.Ecdsa("ec-1");
    private readonly AccessSigningKey _rotated = AccessSigningKey.Rsa("rsa-2");
    private AccessSigningKey[] _published;

    public CloudflareAccessAuthenticationTests()
    {
        _published = [_rsa, _ecdsa];
    }

    [Fact]
    public async Task should_authenticate_a_person_from_an_rs256_token_without_the_cloudflare_proxy()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        using var response = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        var identity = await response.ReadIdentityAsync(AbortToken);

        identity
            .Should()
            .Be(
                new CloudflareAccessTestHost.Identity(
                    Name: "ops@example.com",
                    NameIdentifier: "7335d417-61da-459d-899c-0a01c76a2f94",
                    Email: "ops@example.com",
                    Country: "EG",
                    IdentityType: CloudflareAccessDefaults.UserIdentityType,
                    AuthenticationType: CloudflareAccessDefaults.AuthenticationScheme
                )
            );
        app.Services.GetService<CloudflareProxyRegistration>().Should().BeNull();
        certs
            .Requests.Should()
            .ContainSingle()
            .Which.RequestUri.Should()
            .Be(new Uri(CloudflareAccessTestHost.CertsUrl));
    }

    [Fact]
    public async Task should_authenticate_a_person_from_an_es256_token_and_name_them_by_sub_when_the_token_has_no_email()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var token = new AccessToken { Email = null, Country = null }.Sign(_ecdsa.Credentials, _time);

        using var response = await app.GetMeAsync(token, AbortToken);
        var identity = await response.ReadIdentityAsync(AbortToken);

        identity.Name.Should().Be("7335d417-61da-459d-899c-0a01c76a2f94");
        identity.NameIdentifier.Should().Be("7335d417-61da-459d-899c-0a01c76a2f94");
        identity.Email.Should().BeNull();
        identity.Country.Should().BeNull();
        identity.IdentityType.Should().Be(CloudflareAccessDefaults.UserIdentityType);
    }

    [Fact]
    public async Task should_authenticate_a_service_token_by_its_common_name_when_service_tokens_are_allowed()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.AllowServiceTokens = true,
            cancellationToken: AbortToken
        );

        using var response = await app.GetMeAsync(AccessToken.ServiceToken.Sign(_rsa.Credentials, _time), AbortToken);
        var identity = await response.ReadIdentityAsync(AbortToken);

        identity.Name.Should().Be("ci-bot.access");
        identity.NameIdentifier.Should().Be("ci-bot.access");
        identity.Email.Should().BeNull();
        identity.IdentityType.Should().Be(CloudflareAccessDefaults.ServiceTokenIdentityType);
    }

    [Fact]
    public async Task should_reject_a_service_token_by_default()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        using var response = await app.GetMeAsync(AccessToken.ServiceToken.Sign(_rsa.Credentials, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_give_no_result_when_the_request_carries_no_token_so_another_scheme_may_run()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        await using var scope = app.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };

        var result = await context.AuthenticateAsync(CloudflareAccessDefaults.AuthenticationScheme);

        result.None.Should().BeTrue();
        certs.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_fail_rather_than_give_no_result_when_the_token_is_invalid()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        await using var scope = app.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Headers[CloudflareAccessDefaults.HeaderName] = "not-a-token";

        var result = await context.AuthenticateAsync(CloudflareAccessDefaults.AuthenticationScheme);

        result.None.Should().BeFalse();
        result.Succeeded.Should().BeFalse();
        result.Failure!.Message.Should().Be("The Cloudflare Access token is not valid.");
    }

    private static readonly Dictionary<string, Func<AccessToken, AccessToken>> _InvalidClaims = new(
        StringComparer.Ordinal
    )
    {
        { "wrong audience", static token => token with { Audience = "another-application" } },
        { "wrong issuer", static token => token with { Issuer = "https://otherteam.cloudflareaccess.com" } },
        { "an organization token", static token => token with { Type = "org" } },
        { "no type", static token => token with { Type = null } },
        { "no sub and no common_name", static token => token with { Subject = "", Email = null } },
        { "no sub claim and no common_name", static token => token with { Subject = null, Email = null } },
    };

    public static TheoryData<string> InvalidClaims => [.. _InvalidClaims.Keys];

    [Theory]
    [MemberData(nameof(InvalidClaims))]
    public async Task should_reject_a_signed_token_with_invalid_claims(string reason)
    {
        var mutate = _InvalidClaims[reason];
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.AllowServiceTokens = true,
            cancellationToken: AbortToken
        );

        using var response = await app.GetMeAsync(mutate(new AccessToken()).Sign(_rsa.Credentials, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, reason);
    }

    [Fact]
    public async Task should_reject_a_token_signed_by_another_key_under_a_published_key_id()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var forger = AccessSigningKey.Rsa(_rsa.Credentials.Key.KeyId);

        using var response = await app.GetMeAsync(new AccessToken().Sign(forger.Credentials, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_reject_a_token_whose_algorithm_does_not_fit_the_key_its_key_id_names()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        // An ES256 signature under the RSA key's ID: the published key the ID names cannot verify it.
        var mismatched = new SigningCredentials(
            new ECDsaSecurityKey(((ECDsaSecurityKey)_ecdsa.Credentials.Key).ECDsa) { KeyId = "rsa-1" },
            SecurityAlgorithms.EcdsaSha256
        );

        using var response = await app.GetMeAsync(new AccessToken().Sign(mismatched, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_reject_a_token_once_it_expires_on_the_scheme_clock()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var token = new AccessToken { Lifetime = TimeSpan.FromMinutes(5) }.Sign(_rsa.Credentials, _time);

        using var fresh = await app.GetMeAsync(token, AbortToken);
        // Past the expiry, but inside the default two-minute skew.
        _time.Advance(TimeSpan.FromMinutes(6));
        using var withinSkew = await app.GetMeAsync(token, AbortToken);
        _time.Advance(TimeSpan.FromMinutes(1));
        using var expired = await app.GetMeAsync(token, AbortToken);

        fresh.StatusCode.Should().Be(HttpStatusCode.OK);
        withinSkew.StatusCode.Should().Be(HttpStatusCode.OK);
        expired.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_reject_a_token_longer_than_max_token_length_before_fetching_keys()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.MaxTokenLength = 64,
            cancellationToken: AbortToken
        );

        using var response = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_reject_a_request_with_two_token_headers()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var token = new AccessToken().Sign(_rsa.Credentials, _time);
        using var request = new HttpRequestMessage(HttpMethod.Get, CloudflareAccessTestHost.MePath);
        request.Headers.TryAddWithoutValidation(CloudflareAccessDefaults.HeaderName, [token, token]);
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_ignore_the_cf_authorization_cookie_by_default()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        using var response = await app.GetMeAsync(
            token: null,
            AbortToken,
            cookie: new AccessToken().Sign(_rsa.Credentials, _time)
        );

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_read_the_cf_authorization_cookie_when_the_header_is_absent_and_cookie_fallback_is_on()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.AllowCookieFallback = true,
            cancellationToken: AbortToken
        );
        var valid = new AccessToken().Sign(_rsa.Credentials, _time);
        var foreign = new AccessToken { Audience = "another-application" }.Sign(_rsa.Credentials, _time);

        using var fromCookie = await app.GetMeAsync(token: null, AbortToken, cookie: valid);
        // The header wins over the cookie, so a stale cookie cannot override what the edge sent.
        using var headerWins = await app.GetMeAsync(foreign, AbortToken, cookie: valid);

        (await fromCookie.ReadIdentityAsync(AbortToken)).Email.Should().Be("ops@example.com");
        headerWins.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task should_fetch_the_keys_again_when_a_token_names_a_rotated_key()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var before = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);

        _published = [_rsa, _rotated];
        _time.Advance(_PastCooldown);
        using var after = await app.GetMeAsync(new AccessToken().Sign(_rotated.Credentials, _time), AbortToken);

        before.StatusCode.Should().Be(HttpStatusCode.OK);
        after.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task should_not_fetch_the_keys_again_within_the_cooldown()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var warmUp = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        _published = [_rsa, _rotated];
        var rotatedToken = new AccessToken().Sign(_rotated.Credentials, _time);

        using var withinCooldown = await app.GetMeAsync(rotatedToken, AbortToken);
        _time.Advance(_PastCooldown);
        using var afterCooldown = await app.GetMeAsync(rotatedToken, AbortToken);

        withinCooldown.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        afterCooldown.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(2);
    }

    private static readonly Dictionary<string, Func<AccessSigningKey, FakeTimeProvider, string>> _ForgedTokens = new(
        StringComparer.Ordinal
    )
    {
        { "garbage", static (_, _) => "garbage.garbage.garbage" },
        { "not a JWS", static (_, _) => "not-a-token" },
        { "alg none", static (key, time) => new AccessToken().Unsigned(key.Credentials.Key.KeyId, time) },
        {
            "alg HS256",
            static (key, time) =>
                new AccessToken().Sign(
                    new SigningCredentials(
                        new SymmetricSecurityKey(new byte[32]) { KeyId = key.Credentials.Key.KeyId },
                        SecurityAlgorithms.HmacSha256
                    ),
                    time
                )
        },
        {
            "no key ID",
            static (key, time) =>
                new AccessToken().Sign(
                    new SigningCredentials(
                        new RsaSecurityKey(((RsaSecurityKey)key.Credentials.Key).Rsa),
                        SecurityAlgorithms.RsaSha256
                    ),
                    time
                )
        },
        {
            "wrong issuer",
            static (key, time) =>
                new AccessToken { Issuer = "https://otherteam.cloudflareaccess.com" }.Sign(key.Credentials, time)
        },
        {
            "wrong audience",
            static (key, time) => new AccessToken { Audience = "another-application" }.Sign(key.Credentials, time)
        },
        {
            "expired",
            static (key, time) => new AccessToken { Lifetime = TimeSpan.FromMinutes(-10) }.Sign(key.Credentials, time)
        },
    };

    public static TheoryData<string> ForgedTokens => [.. _ForgedTokens.Keys];

    [Theory]
    [MemberData(nameof(ForgedTokens))]
    public async Task should_not_spend_a_key_fetch_on_a_forged_token_naming_an_unknown_key(string reason)
    {
        var forge = _ForgedTokens[reason];
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var warmUp = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        _published = [_rsa, _rotated];
        _time.Advance(_PastCooldown);

        using var forged = await app.GetMeAsync(forge(_rotated, _time), AbortToken);
        var callsAfterForgery = certs.CallCount;
        // The cooldown is still unspent, so the genuine token signed with the new key fetches the keys at once.
        using var genuine = await app.GetMeAsync(new AccessToken().Sign(_rotated.Credentials, _time), AbortToken);

        forged.StatusCode.Should().Be(HttpStatusCode.Unauthorized, reason);
        callsAfterForgery.Should().Be(1, reason);
        genuine.StatusCode.Should().Be(HttpStatusCode.OK, reason);
        certs.CallCount.Should().Be(2, reason);
    }

    [Fact]
    public async Task should_share_one_key_fetch_between_concurrent_requests_that_need_it()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var certs = new StubHttpMessageHandler(
            async (_, _) =>
            {
                entered.TrySetResult();
                await release.Task;

                return CloudflareAccessTestHost.Keys(_published);
            }
        );
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var token = new AccessToken().Sign(_rsa.Credentials, _time);

        var first = app.GetMeAsync(token, AbortToken);
        await entered.Task.WaitAsync(AbortToken);
        var rest = Enumerable.Range(0, 5).Select(_ => app.GetMeAsync(token, AbortToken)).ToList();
        release.SetResult();
        var responses = await Task.WhenAll([first, .. rest]);

        try
        {
            responses.Should().AllSatisfy(response => response.StatusCode.Should().Be(HttpStatusCode.OK));
            certs.CallCount.Should().Be(1);
        }
        finally
        {
            foreach (var response in responses)
            {
                response.Dispose();
            }
        }
    }

    [Fact]
    public async Task should_fetch_the_keys_again_after_the_automatic_refresh_interval_and_drop_a_retired_key()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var warmUp = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        _published = [_rotated];

        _time.Advance(TimeSpan.FromHours(11));
        using var beforeInterval = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        _time.Advance(TimeSpan.FromHours(1));
        using var afterInterval = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);

        beforeInterval.StatusCode.Should().Be(HttpStatusCode.OK);
        afterInterval.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs.CallCount.Should().Be(2);
    }

    [Fact]
    public async Task should_keep_the_last_keys_when_a_refresh_fails()
    {
        var calls = 0;
        using var certs = new StubHttpMessageHandler(_ =>
            ++calls == 1
                ? CloudflareAccessTestHost.Keys(_published)
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        );
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        using var warmUp = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);

        _time.Advance(CloudflareAccessOptions.DefaultJwksAutomaticRefreshInterval);
        using var afterFailedRefresh = await app.GetMeAsync(
            new AccessToken().Sign(_rsa.Credentials, _time),
            AbortToken
        );

        warmUp.StatusCode.Should().Be(HttpStatusCode.OK);
        afterFailedRefresh.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(2);
    }

    private static readonly Dictionary<string, Func<StubHttpMessageHandler>> _UnusableCertificateEndpoints = new(
        StringComparer.Ordinal
    )
    {
        { "unreachable", static () => StubHttpMessageHandler.FromException(new HttpRequestException("refused")) },
        { "HTTP 503", static () => new StubHttpMessageHandler(HttpStatusCode.ServiceUnavailable) },
        { "not a key set", static () => new StubHttpMessageHandler(HttpStatusCode.OK, "<html></html>", "text/html") },
        { "no keys", static () => new StubHttpMessageHandler(HttpStatusCode.OK, """{"keys":[]}""") },
        { "keys of the wrong shape", static () => new StubHttpMessageHandler(HttpStatusCode.OK, """{"keys":"x"}""") },
    };

    public static TheoryData<string> UnusableCertificateEndpoints => [.. _UnusableCertificateEndpoints.Keys];

    [Theory]
    [MemberData(nameof(UnusableCertificateEndpoints))]
    public async Task should_fail_closed_when_no_keys_were_ever_fetched(string reason)
    {
        var endpoint = _UnusableCertificateEndpoints[reason];
        using var certs = endpoint();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        using var response = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized, reason);
    }

    [Fact]
    public async Task should_bind_the_options_from_configuration_under_a_named_scheme()
    {
        using var certs = _Certs();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["TeamDomain"] = CloudflareAccessTestHost.TeamDomain,
                    ["AllowedAudiences:0"] = CloudflareAccessTestHost.Audience,
                    ["AllowServiceTokens"] = "true",
                }
            )
            .Build();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            register: builder =>
                builder.Services.AddAuthentication("Edge").AddCloudflareAccess("Edge", "Edge access", configuration),
            cancellationToken: AbortToken
        );

        using var response = await app.GetMeAsync(AccessToken.ServiceToken.Sign(_rsa.Credentials, _time), AbortToken);
        var identity = await response.ReadIdentityAsync(AbortToken);

        identity.AuthenticationType.Should().Be("Edge");
        identity.IdentityType.Should().Be(CloudflareAccessDefaults.ServiceTokenIdentityType);
        app.Services.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>()
            .Get("Edge")
            .AllowedAudiences.Should()
            .Equal(CloudflareAccessTestHost.Audience);
    }

    [Fact]
    public async Task should_bind_the_default_scheme_and_a_named_scheme_from_configuration()
    {
        using var certs = _Certs();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Default:TeamDomain"] = CloudflareAccessTestHost.TeamDomain,
                    ["Default:AllowedAudiences:0"] = CloudflareAccessTestHost.Audience,
                    ["Partner:TeamDomain"] = "partner.cloudflareaccess.com",
                    ["Partner:AllowedAudiences:0"] = "partner-application",
                }
            )
            .Build();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            register: builder =>
                builder
                    .Services.AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
                    .AddCloudflareAccess(configuration.GetSection("Default"))
                    .AddCloudflareAccess("Partner", configuration.GetSection("Partner")),
            cancellationToken: AbortToken
        );
        var options = app.Services.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>();

        using var response = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, _time), AbortToken);
        var identity = await response.ReadIdentityAsync(AbortToken);

        identity.AuthenticationType.Should().Be(CloudflareAccessDefaults.AuthenticationScheme);
        options.Get("Partner").TeamDomain.Should().Be("partner.cloudflareaccess.com");
        options.Get("Partner").AllowedAudiences.Should().Equal("partner-application");
    }

    [Fact]
    public async Task should_fail_host_startup_when_the_options_are_invalid()
    {
        using var certs = _Certs();

        var start = async () =>
        {
            await using var app = await CloudflareAccessTestHost.StartAsync(
                certs,
                _time,
                options => options.TeamDomain = "https://myteam.cloudflareaccess.com",
                cancellationToken: AbortToken
            );
        };

        await start.Should().ThrowAsync<OptionsValidationException>().WithMessage("*TeamDomain*");
    }

    [Fact]
    public async Task should_name_configuration_key_when_named_scheme_bound_from_section_is_invalid()
    {
        using var certs = _Certs();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Cloudflare:Partner:TeamDomain"] = "https://partner.cloudflareaccess.com",
                    ["Cloudflare:Partner:AllowedAudiences:0"] = "partner-application",
                }
            )
            .Build();

        var start = async () =>
        {
            await using var app = await CloudflareAccessTestHost.StartAsync(
                certs,
                _time,
                register: builder =>
                    builder
                        .Services.AddAuthentication("Partner")
                        .AddCloudflareAccess("Partner", configuration.GetSection("Cloudflare:Partner")),
                cancellationToken: AbortToken
            );
        };

        await start.Should().ThrowAsync<OptionsValidationException>().WithMessage("*Cloudflare:Partner:TeamDomain*");
    }

    [Fact]
    public async Task should_keep_separate_keys_per_scheme()
    {
        using var certs = new StubHttpMessageHandler(request =>
            string.Equals(request.RequestUri!.Host, CloudflareAccessTestHost.TeamDomain, StringComparison.Ordinal)
                ? CloudflareAccessTestHost.Keys(_rsa)
                : CloudflareAccessTestHost.Keys(_ecdsa)
        );
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            register: builder =>
                builder
                    .Services.AddAuthentication(CloudflareAccessDefaults.AuthenticationScheme)
                    .AddCloudflareAccess(options =>
                    {
                        options.TeamDomain = CloudflareAccessTestHost.TeamDomain;
                        options.AllowedAudiences = [CloudflareAccessTestHost.Audience];
                    })
                    .AddCloudflareAccess("Partner", options =>
                    {
                        options.TeamDomain = "partner.cloudflareaccess.com";
                        options.AllowedAudiences = ["partner-application"];
                    }),
            cancellationToken: AbortToken
        );
        await using var scope = app.Services.CreateAsyncScope();
        var partnerRequest = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        partnerRequest.Request.Headers[CloudflareAccessDefaults.HeaderName] = new AccessToken
        {
            Issuer = "https://partner.cloudflareaccess.com",
            Audience = "partner-application",
        }.Sign(_ecdsa.Credentials, _time);

        var partner = await partnerRequest.AuthenticateAsync("Partner");
        // The partner team's key, already fetched by the partner scheme, must not verify a token for the default team.
        using var crossTeam = await app.GetMeAsync(new AccessToken().Sign(_ecdsa.Credentials, _time), AbortToken);

        partner.Succeeded.Should().BeTrue();
        crossTeam.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs
            .Requests.Select(request => request.RequestUri!.Host)
            .Should()
            .BeEquivalentTo(["partner.cloudflareaccess.com", CloudflareAccessTestHost.TeamDomain]);
    }

    [Fact]
    public async Task should_not_overflow_when_exp_is_near_datetime_max_value()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        // Year 9999 unix timestamp (253402300799) clamps ValidTo to 9999-12-31T23:59:59Z; adding ClockSkew must never throw.
        var forgedMaxExp = new AccessToken().RawJws("RS256", "unknown-kid", 253402300799);
        var validMaxExp = new AccessToken
        {
            ExpiresOverride = new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc),
        }.Sign(_rsa.Credentials, _time);

        using var forgedResponse = await app.GetMeAsync(forgedMaxExp, AbortToken);
        using var validResponse = await app.GetMeAsync(validMaxExp, AbortToken);

        forgedResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_reject_tokens_before_not_before_or_with_nbf_after_exp_and_accept_once_clock_advances()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.ClockSkew = TimeSpan.FromMinutes(2),
            cancellationToken: AbortToken
        );

        var futureNbf = new AccessToken
        {
            NotBeforeOffset = TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1),
            Lifetime = TimeSpan.FromHours(1),
        }.Sign(_rsa.Credentials, _time);
        var nbfAfterExp = new AccessToken().RawJws(
            "RS256",
            "unknown-kid",
            expUnixSeconds: _time.GetUtcNow().AddMinutes(10).ToUnixTimeSeconds(),
            nbfUnixSeconds: _time.GetUtcNow().AddMinutes(20).ToUnixTimeSeconds()
        );

        using var tooEarly = await app.GetMeAsync(futureNbf, AbortToken);
        using var inverted = await app.GetMeAsync(nbfAfterExp, AbortToken);

        tooEarly.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        inverted.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        // Neither pre-key failure should have spent a JWKS fetch.
        certs.CallCount.Should().Be(0);

        _time.Advance(TimeSpan.FromSeconds(2));

        using var nowValid = await app.GetMeAsync(futureNbf, AbortToken);
        nowValid.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task should_reject_non_app_and_disabled_service_tokens_before_fetching_keys()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);

        var orgToken = new AccessToken { Type = "org" }.Sign(_rotated.Credentials, _time);
        var serviceToken = AccessToken.ServiceToken.Sign(_rotated.Credentials, _time);
        var noIdentity = new AccessToken { Subject = "", CommonName = null }.Sign(_rotated.Credentials, _time);

        using var orgResponse = await app.GetMeAsync(orgToken, AbortToken);
        using var serviceResponse = await app.GetMeAsync(serviceToken, AbortToken);
        using var noIdResponse = await app.GetMeAsync(noIdentity, AbortToken);

        orgResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        serviceResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        noIdResponse.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs.CallCount.Should().Be(0);
    }

    [Theory]
    [InlineData("CF_Authorization", "CF_Authorization")]
    [InlineData("CF_Authorization", "cf_authorization")]
    [InlineData("cf_authorization", "CF_Authorization")]
    public async Task should_reject_duplicate_cf_authorization_cookies_when_cookie_fallback_is_on(
        string firstName,
        string secondName
    )
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.AllowCookieFallback = true,
            cancellationToken: AbortToken
        );
        var token = new AccessToken().Sign(_rsa.Credentials, _time);
        using var request = new HttpRequestMessage(HttpMethod.Get, CloudflareAccessTestHost.MePath);
        request.Headers.TryAddWithoutValidation("Cookie", $"{firstName}={token}; {secondName}={token}");

        using var client = app.GetTestClient();
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        certs.CallCount.Should().Be(0);
    }

    [Fact]
    public async Task should_accept_valid_token_within_max_token_length_limit_above_256000_chars()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.MaxTokenLength = CloudflareAccessOptionsValidator.MaxTokenLengthLimit,
            cancellationToken: AbortToken
        );

        var paddedEmail = new string('a', 193_000) + "@example.com";
        var token = new AccessToken { Email = paddedEmail }.Sign(_rsa.Credentials, _time);
        token
            .Length.Should()
            .BeGreaterThan(256_000)
            .And.BeLessThanOrEqualTo(CloudflareAccessOptionsValidator.MaxTokenLengthLimit);

        using var response = await app.GetMeAsync(token, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_allow_idempotent_dispose_and_fail_closed_when_disposed_before_or_during_refresh()
    {
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var blockingCerts = new BlockingHttpMessageHandler(async cancellationToken =>
        {
            fetchStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return CloudflareAccessTestHost.Keys(_rsa);
        });
        await using var app = await CloudflareAccessTestHost.StartAsync(
            blockingCerts,
            _time,
            cancellationToken: AbortToken
        );
        var cache = app.Services.GetRequiredService<CloudflareAccessConfigurationCache>();
        var options = app
            .Services.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>()
            .Get(CloudflareAccessDefaults.AuthenticationScheme);

        var inFlight = cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        await fetchStarted.Task.WaitAsync(AbortToken);

        cache.Dispose();
        var secondDispose = () => cache.Dispose();

        secondDispose.Should().NotThrow();
        (await inFlight).Should().BeNull();

        var afterDispose = await cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );

        afterDispose.Should().BeNull();
    }

    [Fact]
    public async Task should_fail_closed_after_dispose_when_fresh_or_stale_keys_are_cached()
    {
        using var certs = _Certs();
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var cache = app.Services.GetRequiredService<CloudflareAccessConfigurationCache>();
        var options = app
            .Services.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>()
            .Get(CloudflareAccessDefaults.AuthenticationScheme);

        var warmKey = await cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        warmKey.Should().NotBeNull();

        cache.Dispose();

        var afterDisposeFresh = await cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        afterDisposeFresh.Should().BeNull();

        _time.Advance(CloudflareAccessOptions.DefaultJwksAutomaticRefreshInterval);

        var afterDisposeStale = await cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        afterDisposeStale.Should().BeNull();
    }

    [Fact]
    public async Task should_fail_closed_when_disposed_while_stale_refresh_is_in_flight()
    {
        var calls = 0;
        var staleRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var certs = new BlockingHttpMessageHandler(async cancellationToken =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return CloudflareAccessTestHost.Keys(_rsa);
            }

            staleRefreshStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return CloudflareAccessTestHost.Keys(_rsa);
        });
        await using var app = await CloudflareAccessTestHost.StartAsync(certs, _time, cancellationToken: AbortToken);
        var cache = app.Services.GetRequiredService<CloudflareAccessConfigurationCache>();
        var options = app
            .Services.GetRequiredService<IOptionsMonitor<CloudflareAccessOptions>>()
            .Get(CloudflareAccessDefaults.AuthenticationScheme);

        var warmKey = await cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        warmKey.Should().NotBeNull();

        _time.Advance(CloudflareAccessOptions.DefaultJwksAutomaticRefreshInterval);

        var inFlightStaleRefresh = cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        await staleRefreshStarted.Task.WaitAsync(AbortToken);

        cache.Dispose();

        (await inFlightStaleRefresh).Should().BeNull();
    }

    [Fact]
    public async Task should_cancel_in_flight_fetch_cleanly_without_disposing_token_source_on_dispose()
    {
        var events = new List<EventId>();
        using var loggerProvider = new EventCapturingLoggerProvider(events);
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(logging =>
            logging.AddProvider(loggerProvider)
        );
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var certs = new BlockingHttpMessageHandler(async cancellationToken =>
        {
            fetchStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);

            return CloudflareAccessTestHost.Keys(_rsa);
        });
        using var httpClient = new HttpClient(certs, disposeHandler: false);
        var factory = new CallbackHttpClientFactory(() => httpClient);
        using var cache = new CloudflareAccessConfigurationCache(
            factory,
            loggerFactory.CreateLogger<CloudflareAccessConfigurationCache>()
        );
        var options = new CloudflareAccessOptions
        {
            TeamDomain = CloudflareAccessTestHost.TeamDomain,
            AllowedAudiences = [CloudflareAccessTestHost.Audience],
        };

        var inFlight = cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        await fetchStarted.Task.WaitAsync(AbortToken);

        cache.Dispose();

        // Reading DisposeToken after Dispose() proves the CancellationTokenSource was cancelled rather than disposed.
        cache.DisposeToken.IsCancellationRequested.Should().BeTrue();
        (await inFlight).Should().BeNull();
        events.Should().NotContain(static id => id.Name == "CloudflareAccessKeysFetchFailed");
    }

    [Fact]
    public async Task should_discard_keys_when_disposed_before_in_flight_fetch_returns_response()
    {
        var events = new List<EventId>();
        using var loggerProvider = new EventCapturingLoggerProvider(events);
        using var loggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(logging =>
            logging.AddProvider(loggerProvider)
        );
        var fetchEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var certs = new BlockingHttpMessageHandler(async _ =>
        {
            fetchEntered.TrySetResult();
            await releaseFetch.Task.WaitAsync(AbortToken);

            return CloudflareAccessTestHost.Keys(_rsa);
        });
        using var httpClient = new HttpClient(certs, disposeHandler: false);
        var factory = new CallbackHttpClientFactory(() => httpClient);
        using var cache = new CloudflareAccessConfigurationCache(
            factory,
            loggerFactory.CreateLogger<CloudflareAccessConfigurationCache>()
        );
        var options = new CloudflareAccessOptions
        {
            TeamDomain = CloudflareAccessTestHost.TeamDomain,
            AllowedAudiences = [CloudflareAccessTestHost.Audience],
        };

        var inFlight = cache.GetSigningKeyAsync(
            CloudflareAccessDefaults.AuthenticationScheme,
            options,
            "rsa-1",
            _time,
            AbortToken
        );
        await fetchEntered.Task.WaitAsync(AbortToken);

        cache.Dispose();
        releaseFetch.SetResult();

        (await inFlight).Should().BeNull();
        events.Should().NotContain(static id => id.Name == "CloudflareAccessKeysRefreshed");
        events.Should().NotContain(static id => id.Name == "CloudflareAccessKeysFetchFailed");
    }

    [Fact]
    public async Task should_refresh_keys_on_rotation_and_staleness_after_backward_wall_clock_jump()
    {
        var clock = new SkewableTimeProvider(new DateTimeOffset(2030, 1, 1, 9, 0, 0, TimeSpan.Zero));
        var serveRotated = false;
        using var certs = new StubHttpMessageHandler(_ =>
            serveRotated ? CloudflareAccessTestHost.Keys(_rotated) : CloudflareAccessTestHost.Keys(_rsa)
        );
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            clock,
            options =>
            {
                options.JwksRefreshCooldown = TimeSpan.FromSeconds(30);
                options.JwksAutomaticRefreshInterval = TimeSpan.FromMinutes(5);
            },
            cancellationToken: AbortToken
        );

        using var initial = await app.GetMeAsync(new AccessToken().Sign(_rsa.Credentials, clock), AbortToken);
        initial.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(1);

        // Step wall clock backward by 10 minutes while monotonic time advances past the 30s cooldown.
        clock.StepWallClock(TimeSpan.FromMinutes(-10));
        clock.AdvanceMonotonic(TimeSpan.FromSeconds(31));
        serveRotated = true;

        using var rotatedResponse = await app.GetMeAsync(
            new AccessToken().Sign(_rotated.Credentials, clock),
            AbortToken
        );
        rotatedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(2);

        // Advance monotonic time past JwksAutomaticRefreshInterval while wall clock is still behind initial fetch.
        clock.AdvanceMonotonic(TimeSpan.FromMinutes(6));

        using var staleRefresh = await app.GetMeAsync(new AccessToken().Sign(_rotated.Credentials, clock), AbortToken);
        staleRefresh.StatusCode.Should().Be(HttpStatusCode.OK);
        certs.CallCount.Should().Be(3);
    }

    [Fact]
    public async Task should_preserve_cooldown_and_keep_shared_fetch_alive_when_first_caller_aborts()
    {
        var fetchStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFetch = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var certs = new BlockingHttpMessageHandler(async cancellationToken =>
        {
            Interlocked.Increment(ref calls);
            fetchStarted.TrySetResult();
            await releaseFetch.Task.WaitAsync(cancellationToken);

            return CloudflareAccessTestHost.Keys(_rsa);
        });
        await using var app = await CloudflareAccessTestHost.StartAsync(
            certs,
            _time,
            options => options.JwksRefreshCooldown = TimeSpan.FromSeconds(30),
            cancellationToken: AbortToken
        );
        var validToken = new AccessToken().Sign(_rsa.Credentials, _time);
        var unknownKidToken = new AccessToken().Sign(_rotated.Credentials, _time);

        await _RunAbortedFirstCallerAsync(app, validToken, fetchStarted, releaseFetch, AbortToken);
        calls.Should().Be(1);

        // A follow-up unknown-kid request inside the cooldown must not start a second fetch.
        using var throttled = await app.GetMeAsync(unknownKidToken, AbortToken);
        throttled.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        calls.Should().Be(1);
    }

    private static async Task _RunAbortedFirstCallerAsync(
        WebApplication app,
        string validToken,
        TaskCompletionSource fetchStarted,
        TaskCompletionSource releaseFetch,
        CancellationToken abortToken
    )
    {
        using var firstAbort = new CancellationTokenSource();
        var firstAbortToken = firstAbort.Token;
        var firstRequest = app.GetMeAsync(validToken, firstAbortToken);
        await fetchStarted.Task.WaitAsync(abortToken);

        // Second request joins the same in-flight fetch.
        var secondRequest = app.GetMeAsync(validToken, abortToken);

        // First caller aborts its request; the shared fetch must continue for the second caller and count against cooldown.
        await firstAbort.CancelAsync();

        var firstCancelled = false;

        try
        {
            using var cancelled = await firstRequest;
        }
        catch (OperationCanceledException)
        {
            firstCancelled = true;
        }
        finally
        {
            releaseFetch.TrySetResult();
        }

        firstCancelled.Should().BeTrue();
        using var secondResponse = await secondRequest;
        secondResponse.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private sealed class BlockingHttpMessageHandler(Func<CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        ) => respond(cancellationToken);
    }

    private sealed class CallbackHttpClientFactory(Func<HttpClient> createClient) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => createClient();
    }

    private sealed class EventCapturingLoggerProvider(List<EventId> events) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            lock (events)
            {
                events.Add(eventId);
            }
        }

        public void Dispose() { }
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _rsa.Dispose();
        _ecdsa.Dispose();
        _rotated.Dispose();

        return base.DisposeAsyncCore();
    }

    private sealed class SkewableTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _utcNow = start;
        private long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override long GetTimestamp() => _timestamp;

        public void StepWallClock(TimeSpan delta) => _utcNow += delta;

        public void AdvanceMonotonic(TimeSpan delta) => _timestamp += delta.Ticks;
    }

    private StubHttpMessageHandler _Certs() => new(_ => CloudflareAccessTestHost.Keys(_published));
}
