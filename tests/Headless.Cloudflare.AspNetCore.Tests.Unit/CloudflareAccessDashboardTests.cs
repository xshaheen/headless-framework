// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Headless.Cloudflare;
using Headless.Dashboard;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Net.Http.Headers;

namespace Tests;

/// <summary>
/// The dashboard shell in host mode over the Cloudflare Access scheme: an operator who passed Access gets a dashboard
/// session from the token alone, and the view and operate policies read the Access claims.
/// </summary>
public sealed class CloudflareAccessDashboardTests : TestBase
{
    private const string _ApplicationName = "cf-access-tests";
    private const string _SessionCookie = "__Host-headless-dashboard-" + _ApplicationName;
    private const string _ViewPolicy = "dashboard-view";
    private const string _OperatePolicy = "dashboard-operate";

    private readonly FakeTimeProvider _time = CloudflareAccessTestHost.NewTime();
    private readonly AccessSigningKey _key = AccessSigningKey.Rsa("rsa-1");

    [Fact]
    public async Task should_issue_a_dashboard_session_to_a_person_signed_in_through_cloudflare_access()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        using var client = _Client(app);

        using var signIn = await _SignInAsync(client, new AccessToken().Sign(_key.Credentials, _time));
        var cookie = _SetCookie(signIn);
        var info = await _InfoAsync(client, cookie);

        signIn.StatusCode.Should().Be(HttpStatusCode.Redirect);
        signIn.Headers.Location!.OriginalString.Should().Be("/headless/");
        cookie.Should().NotBeNull();
        info.GetProperty("mode").GetString().Should().Be("host");
        info.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        info.GetProperty("name").GetString().Should().Be("ops@example.com");
        info.GetProperty("canOperate").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task should_let_a_person_the_operate_policy_refuses_view_but_not_operate()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        using var client = _Client(app);

        using var signIn = await _SignInAsync(
            client,
            new AccessToken { Email = "viewer@example.com" }.Sign(_key.Credentials, _time)
        );
        var info = await _InfoAsync(client, _SetCookie(signIn));

        signIn.StatusCode.Should().Be(HttpStatusCode.Redirect);
        info.GetProperty("authenticated").GetBoolean().Should().BeTrue();
        info.GetProperty("name").GetString().Should().Be("viewer@example.com");
        info.GetProperty("canOperate").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task should_refuse_a_dashboard_session_to_a_service_token_when_the_view_policy_requires_a_person()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        using var client = _Client(app);

        using var signIn = await _SignInAsync(client, AccessToken.ServiceToken.Sign(_key.Credentials, _time));

        signIn.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        _SetCookie(signIn).Should().BeNull();
    }

    [Fact]
    public async Task should_answer_401_to_sign_in_without_an_access_token()
    {
        using var certs = new StubHttpMessageHandler(_ => CloudflareAccessTestHost.Keys(_key));
        await using var app = await _StartAsync(certs);
        using var client = _Client(app);

        using var signIn = await _SignInAsync(client, token: null);

        signIn.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _SetCookie(signIn).Should().BeNull();
    }

    protected override ValueTask DisposeAsyncCore()
    {
        _key.Dispose();

        return base.DisposeAsyncCore();
    }

    private async Task<WebApplication> _StartAsync(HttpMessageHandler certs)
    {
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { ApplicationName = _ApplicationName }
        );
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<TimeProvider>(_time);
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();

        // Service tokens authenticate, so the view policy alone keeps machines out of the dashboard.
        builder
            .Services.AddAuthentication()
            .AddCloudflareAccess(options =>
            {
                options.TeamDomain = CloudflareAccessTestHost.TeamDomain;
                options.AllowedAudiences = [CloudflareAccessTestHost.Audience];
                options.AllowServiceTokens = true;
            });
        builder
            .Services.AddAuthorizationBuilder()
            .AddPolicy(
                _ViewPolicy,
                policy =>
                    policy
                        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
                        .RequireClaim(
                            CloudflareAccessDefaults.IdentityTypeClaimType,
                            CloudflareAccessDefaults.UserIdentityType
                        )
            )
            .AddPolicy(
                _OperatePolicy,
                policy =>
                    policy
                        .AddAuthenticationSchemes(CloudflareAccessDefaults.AuthenticationScheme)
                        .RequireClaim(
                            CloudflareAccessDefaults.IdentityTypeClaimType,
                            CloudflareAccessDefaults.UserIdentityType
                        )
                        .RequireClaim(ClaimTypes.Email, "ops@example.com")
            );
        builder.Services.AddHeadlessDashboard(dashboard =>
            dashboard.WithHostAuthentication(host =>
            {
                host.ViewPolicy = _ViewPolicy;
                host.OperatePolicy = _OperatePolicy;
            })
        );
        CloudflareAccessTestHost.UseStubCertificates(builder.Services, certs);

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapHeadlessDashboard();

        try
        {
            await app.StartAsync(AbortToken);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }

        return app;
    }

    private static HttpClient _Client(WebApplication app)
    {
        var client = app.GetTestClient();
        // The session cookie is Secure, so it is issued and read only on an https request.
        client.BaseAddress = new Uri("https://localhost");

        return client;
    }

    private async Task<HttpResponseMessage> _SignInAsync(HttpClient client, string? token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/headless/auth/sign-in?returnUrl=%2Fheadless%2F");

        if (token is not null)
        {
            request.Headers.TryAddWithoutValidation(CloudflareAccessDefaults.HeaderName, token);
        }

        return await client.SendAsync(request, AbortToken);
    }

    private async Task<JsonElement> _InfoAsync(HttpClient client, string? cookie)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/headless/api/auth/info");

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        using var response = await client.SendAsync(request, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));

        return document.RootElement.Clone();
    }

    private static string? _SetCookie(HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var values))
        {
            return null;
        }

        var cookie = SetCookieHeaderValue
            .ParseList([.. values])
            .FirstOrDefault(cookie => string.Equals(cookie.Name.Value, _SessionCookie, StringComparison.Ordinal));

        return cookie is null ? null : $"{cookie.Name}={cookie.Value}";
    }
}
