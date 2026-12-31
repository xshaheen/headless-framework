// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using Headless.Api;
using Headless.Authentication;
using Headless.Authentication.AspNetCore;
using Headless.Authentication.AspNetCore.Internal;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using SetCookieHeaderValue = Microsoft.Net.Http.Headers.SetCookieHeaderValue;

namespace Tests;

[ApiController]
[Route("mvc-csrf")]
public sealed class SameOriginTestController : ControllerBase
{
    [HttpPost("refresh")]
    [RequireSameOrigin]
    public IActionResult Refresh() => Ok(new { ok = true });
}

public sealed class BrowserTransportAndSameOriginTests : TestBase
{
    [Fact]
    public async Task should_enforce_same_origin_identically_on_mvc_and_minimal_api()
    {
        await using var app = await _BuildSameOriginAppAsync(
            configureSameOrigin: options =>
            {
                options.AllowedOrigins.Add("https://app.example.com");
                options.IsOriginAllowed = static origin =>
                    string.Equals(origin, "http://localhost:5173", StringComparison.OrdinalIgnoreCase);
            },
            registerProblemDetailsCreator: true
        );
        using var client = app.GetTestClient();

        string[] routes = ["/mvc-csrf/refresh", "/minimal-csrf/refresh"];

        foreach (var route in routes)
        {
            // 1. Neither Origin nor Sec-Fetch-Site -> 403 ProblemDetails with auth:cross_site_request.
            using (var missing = new HttpRequestMessage(HttpMethod.Post, route))
            {
                var resp = await client.SendAsync(missing, AbortToken);
                resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
                var body = await resp.Content.ReadAsStringAsync(AbortToken);
                using var doc = JsonDocument.Parse(body);
                doc.RootElement.GetProperty("error")
                    .GetProperty("code")
                    .GetString()
                    .Should()
                    .Be("auth:cross_site_request");
            }

            // 2. Exact self-origin + same-origin -> 200.
            using (var self = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                self.Headers.TryAddWithoutValidation("Origin", "https://api.example.com");
                self.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
                (await client.SendAsync(self, AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            // 3. Allowed origin + same-site -> 200.
            using (var allowed = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                allowed.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
                allowed.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
                (await client.SendAsync(allowed, AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            // 4. Dynamic predicate origin without Sec-Fetch-Site -> 200.
            using (var dynamicOrigin = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                dynamicOrigin.Headers.TryAddWithoutValidation("Origin", "http://localhost:5173");
                (await client.SendAsync(dynamicOrigin, AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
            }

            // 5. Allowed origin but Sec-Fetch-Site: cross-site -> 403.
            using (var crossSite = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                crossSite.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
                crossSite.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "cross-site");
                (await client.SendAsync(crossSite, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // 6. same-site without Origin (untrusted sibling subdomain) -> 403.
            using (var sameSiteOnly = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                sameSiteOnly.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
                (await client.SendAsync(sameSiteOnly, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // 7. Sec-Fetch-Site: none (typed URL/bookmark) -> 403.
            using (var fetchNone = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                fetchNone.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "none");
                (await client.SendAsync(fetchNone, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // 8. Contradictory metadata: allowlisted sibling Origin + Sec-Fetch-Site: same-origin -> 403.
            using (var contradictory = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}"))
            {
                contradictory.Headers.TryAddWithoutValidation("Origin", "https://app.example.com");
                contradictory.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
                (await client.SendAsync(contradictory, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
            }

            // 9. Repeated Origin headers -> 403.
            using var dupOrigin = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}");
            dupOrigin.Headers.TryAddWithoutValidation("Origin", ["https://api.example.com", "https://evil.example"]);
            dupOrigin.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            (await client.SendAsync(dupOrigin, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }
    }

    [Fact]
    public async Task should_enforce_required_header_and_fallback_problem_details_without_creator()
    {
        await using var app = await _BuildSameOriginAppAsync(
            configureSameOrigin: options =>
            {
                options.RequiredHeaderName = "X-Requested-With";
                options.RejectionError = static () => new ForbiddenError("custom:csrf", "Custom CSRF failure.");
            },
            registerProblemDetailsCreator: false
        );
        using var client = app.GetTestClient();

        using (var noHeader = new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/minimal-csrf/refresh"))
        {
            noHeader.Headers.TryAddWithoutValidation("Origin", "https://api.example.com");
            noHeader.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
            var resp = await client.SendAsync(noHeader, AbortToken);
            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden);
            var body = await resp.Content.ReadAsStringAsync(AbortToken);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("error").GetProperty("code").GetString().Should().Be("custom:csrf");
        }

        using var withHeader = new HttpRequestMessage(HttpMethod.Post, "https://api.example.com/minimal-csrf/refresh");
        withHeader.Headers.TryAddWithoutValidation("Origin", "https://api.example.com");
        withHeader.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        withHeader.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");
        (await client.SendAsync(withHeader, AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task should_localize_same_origin_rejection_detail_through_error_description_localizer()
    {
        const string localizedDetail = "Localized cross-site rejection.";
        await using var app = await _BuildSameOriginAppAsync(
            configureSameOrigin: _ => { },
            registerProblemDetailsCreator: true,
            errorLocalizer: new FixedErrorDescriptionLocalizer(
                AuthenticationErrors.Codes.CrossSiteRequest,
                localizedDetail
            )
        );
        using var client = app.GetTestClient();

        foreach (var route in new[] { "/mvc-csrf/refresh", "/minimal-csrf/refresh" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route);
            var response = await client.SendAsync(request, AbortToken);
            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);

            var body = await response.Content.ReadAsStringAsync(AbortToken);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("detail").GetString().Should().Be(localizedDetail);
            doc.RootElement.GetProperty("error").GetProperty("message").GetString().Should().Be(localizedDetail);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("", "")]
    [InlineData(" ", "\t")]
    public void should_reject_repeated_empty_or_whitespace_required_header_values(params string[] headerValues)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("api.example.com");
        httpContext.Request.Headers.Origin = "https://api.example.com";
        httpContext.Request.Headers[SameOriginRequestValidator.SecFetchSiteHeaderName] = "same-origin";
        httpContext.Request.Headers.XRequestedWith = headerValues;

        var options = new SameOriginOptions { RequiredHeaderName = "X-Requested-With" };

        SameOriginRequestValidator.IsSameOrigin(httpContext.Request, options).Should().BeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_write_read_and_delete_refresh_token_cookie_with_hardened_attributes(bool persistent)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddAspNetCore();
            auth.AddRefreshTokenCookie();
        });

        await using var app = builder.Build();
        app.MapPost("/cookie/write", (IRefreshTokenCookie cookie, TimeProvider time) =>
        {
            var lifetimeClass = persistent ? SessionLifetimeClass.Persistent : SessionLifetimeClass.Standard;
            cookie.Write(
                "refresh-token-value-123",
                _MakeCookieSession(time, null, TimeSpan.FromDays(7), lifetimeClass)
            );
            return Results.Ok();
        });
        app.MapGet("/cookie/read", (IRefreshTokenCookie cookie) => Results.Ok(new { value = cookie.Read() }));
        app.MapPost("/cookie/delete", (IRefreshTokenCookie cookie) =>
        {
            cookie.Delete();
            return Results.Ok();
        });
        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        // 1. Write emits __Host-headless_session with Secure, HttpOnly, SameSite=Strict, Path=/, no Domain.
        var writeResp = await client.PostAsync("https://api.example.com/cookie/write", content: null, AbortToken);
        writeResp.StatusCode.Should().Be(HttpStatusCode.OK);
        var setCookie = writeResp.Headers.GetValues("Set-Cookie").Single();
        setCookie.Should().Contain("__Host-headless_session=refresh-token-value-123");
        setCookie.Should().Contain("path=/");
        setCookie.Should().Contain("secure");
        setCookie.Should().Contain("httponly");
        setCookie.Should().Contain("samesite=strict");
        setCookie.Should().NotContain("domain=");
        setCookie.Should().NotContain("max-age");

        if (persistent)
        {
            setCookie.Should().Contain("expires=Sun, 27 Dec 2026 12:00:00 GMT");
        }
        else
        {
            setCookie.Should().NotContain("expires");
        }

        // 2. Read returns the cookie value when sent, and null when absent.
        var emptyRead = await client.GetStringAsync("https://api.example.com/cookie/read", AbortToken);
        using (var doc = JsonDocument.Parse(emptyRead))
        {
            doc.RootElement.GetProperty("value").ValueKind.Should().Be(JsonValueKind.Null);
        }

        using (var readReq = new HttpRequestMessage(HttpMethod.Get, "https://api.example.com/cookie/read"))
        {
            readReq.Headers.TryAddWithoutValidation("Cookie", "__Host-headless_session=refresh-token-value-123");
            var readResp = await client.SendAsync(readReq, AbortToken);
            var body = await readResp.Content.ReadAsStringAsync(AbortToken);
            using var doc = JsonDocument.Parse(body);
            doc.RootElement.GetProperty("value").GetString().Should().Be("refresh-token-value-123");
        }

        // 3. Delete emits expired __Host- cookie with matching secure + path=/ attributes.
        var deleteResp = await client.PostAsync("https://api.example.com/cookie/delete", content: null, AbortToken);
        var deleteCookie = deleteResp.Headers.GetValues("Set-Cookie").Single();
        deleteCookie.Should().Contain("__Host-headless_session=;");
        deleteCookie.Should().Contain("expires=Thu, 01 Jan 1970 00:00:00 GMT");
        deleteCookie.Should().Contain("secure");
        deleteCookie.Should().Contain("httponly");
        deleteCookie.Should().Contain("path=/");
        deleteCookie.Should().Contain("samesite=strict");
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    [InlineData(null)]
    public async Task should_write_session_cookie_on_the_store_clock_when_the_host_clock_differs(int? hostLeadsByDays)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _BuildCookieProvider(clock);
        var cookie = provider.GetRequiredService<IRefreshTokenCookie>();
        var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var session = _MakeCookieSession(clock, hostLeadsByDays, idleLifetime: TimeSpan.FromDays(1));

        cookie.Write("token", session, persistent: true);

        var written = SetCookieHeaderValue.Parse(context.Response.Headers.SetCookie.ToString());
        written.Value.ToString().Should().Be("token");
        written.Expires.Should().Be(session.IdleExpiresAt);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    [InlineData(null)]
    public async Task should_refuse_persistent_session_cookie_when_the_session_expired_on_the_store_clock(
        int? hostLeadsByDays
    )
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _BuildCookieProvider(clock);
        var cookie = provider.GetRequiredService<IRefreshTokenCookie>();
        var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var session = _MakeCookieSession(clock, hostLeadsByDays, idleLifetime: TimeSpan.Zero);

        var act = () => cookie.Write("token", session, persistent: true);

        act.Should().Throw<InvalidOperationException>().WithMessage("*already-expired session*");
        context.Response.Headers.SetCookie.Should().BeEmpty();
    }

    [Theory]
    [InlineData(SessionLifetimeClass.Standard, null)]
    [InlineData(SessionLifetimeClass.ShortLived, null)]
    [InlineData(SessionLifetimeClass.Persistent, false)]
    public async Task should_write_session_cookie_without_expiry_when_not_persistent(
        SessionLifetimeClass lifetimeClass,
        bool? persistent
    )
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _BuildCookieProvider(clock);
        var cookie = provider.GetRequiredService<IRefreshTokenCookie>();
        var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext!;

        // No offset and an expiry behind the host clock: a live session from a custom store whose clock runs behind.
        cookie.Write("token", _MakeCookieSession(clock, null, TimeSpan.FromMinutes(-5), lifetimeClass), persistent);

        var written = SetCookieHeaderValue.Parse(context.Response.Headers.SetCookie.ToString());
        written.Expires.Should().BeNull();
        written.MaxAge.Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_write_cookie_with_the_given_expiry_when_the_app_owns_the_session(bool persistent)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _BuildCookieProvider(clock);
        var cookie = provider.GetRequiredService<IRefreshTokenCookie>();
        var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext!;
        var expiresAt = clock.GetUtcNow().AddDays(7);

        cookie.Write("token", persistent ? expiresAt : null);

        var written = SetCookieHeaderValue.Parse(context.Response.Headers.SetCookie.ToString());
        written.Name.ToString().Should().Be("__Host-headless_session");
        written.Value.ToString().Should().Be("token");
        written.Expires.Should().Be(persistent ? expiresAt : null);
        written.MaxAge.Should().BeNull();
        written.Path.ToString().Should().Be("/");
        written.Secure.Should().BeTrue();
        written.HttpOnly.Should().BeTrue();
        written.SameSite.Should().Be(Microsoft.Net.Http.Headers.SameSiteMode.Strict);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task should_refuse_a_cookie_expiry_that_is_not_in_the_future(int secondsFromNow)
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        await using var provider = _BuildCookieProvider(clock);
        var cookie = provider.GetRequiredService<IRefreshTokenCookie>();
        var context = provider.GetRequiredService<IHttpContextAccessor>().HttpContext!;

        var act = () => cookie.Write("token", clock.GetUtcNow().AddSeconds(secondsFromNow));

        act.Should().Throw<InvalidOperationException>().WithMessage("*Write(token, session)*");
        context.Response.Headers.SetCookie.Should().BeEmpty();
    }

    private static ServiceProvider _BuildCookieProvider(FakeTimeProvider clock)
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddHeadlessAuthentication(auth => auth.AddRefreshTokenCookie());
        services.AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = new DefaultHttpContext() });
        return services.BuildServiceProvider();
    }

    private static SessionRecord _MakeCookieSession(
        TimeProvider clock,
        int? hostLeadsByDays,
        TimeSpan idleLifetime,
        SessionLifetimeClass lifetimeClass = SessionLifetimeClass.Standard
    )
    {
        TimeSpan? offset = hostLeadsByDays is { } days ? TimeSpan.FromDays(days) : null;
        var storeNow = clock.GetUtcNow() - (offset ?? TimeSpan.Zero);

        return new SessionRecord
        {
            SessionId = Guid.NewGuid(),
            SubjectId = "u1",
            LifetimeClass = lifetimeClass,
            Generation = 1,
            CreatedAt = storeNow,
            IdleExpiresAt = storeNow + idleLifetime,
            AbsoluteExpiresAt = storeNow.AddDays(7),
            StoreClockOffset = offset,
            FactorProofs = [],
        };
    }

    [Fact]
    public async Task should_keep_each_realm_session_when_the_other_realm_refreshes_or_signs_out()
    {
        // given one host with two realms, and one browser signed in to both
        using var tenantRsa = RSA.Create(2048);
        using var adminRsa = RSA.Create(2048);
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s => s.Pepper = "realm-cookie-session-pepper-at-least-32-chars-001");
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://tenant.example.test";
                j.Audiences = ["tenant-api"];
                j.AddRsaPemKey("tenant-k1", tenantRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddJwtRealm("admin", j =>
            {
                j.Issuer = "https://admin.example.test";
                j.Audiences = ["admin-api"];
                j.AddRsaPemKey("admin-k1", adminRsa.ExportPkcs8PrivateKeyPem(), "RS256", isActive: true);
            });
            auth.AddRefreshTokenCookie();
            auth.AddRefreshTokenCookie("admin", options => options.Name = "__Host-admin_session");
        });

        await using var app = builder.Build();
        _MapSessionEndpoints(app, realm: null, prefix: "/tenant");
        _MapSessionEndpoints(app, realm: "admin", prefix: "/admin");
        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();
        var browser = new Dictionary<string, string>(StringComparer.Ordinal);

        await _PostAsBrowserAsync(client, browser, "/tenant/sign-in");
        await _PostAsBrowserAsync(client, browser, "/admin/sign-in");
        browser.Keys.Should().BeEquivalentTo("__Host-headless_session", "__Host-admin_session");
        var tenantToken = browser["__Host-headless_session"];
        var adminToken = browser["__Host-admin_session"];

        // when the admin realm refreshes, then only its own cookie is rewritten
        (await _PostAsBrowserAsync(client, browser, "/admin/refresh")).Should().Equal("__Host-admin_session");
        browser["__Host-admin_session"].Should().NotBe(adminToken);
        browser["__Host-headless_session"].Should().Be(tenantToken);

        // when the admin realm signs out, then the default realm still holds a session it can refresh
        (await _PostAsBrowserAsync(client, browser, "/admin/sign-out")).Should().Equal("__Host-admin_session");
        browser.Keys.Should().Equal("__Host-headless_session");
        (await _PostAsBrowserAsync(client, browser, "/tenant/refresh")).Should().Equal("__Host-headless_session");
        browser["__Host-headless_session"].Should().NotBe(tenantToken);
    }

    [Theory]
    [InlineData("__Host-session", "/", "__Host-session", "/")]
    [InlineData("__Secure-session", "/", "__Secure-session", "/admin")]
    [InlineData("__Host-session", "/", "__Host-SESSION", "/")]
    public async Task should_fail_startup_when_two_refresh_token_cookies_share_a_name(
        string defaultName,
        string defaultPath,
        string adminName,
        string adminPath
    )
    {
        await using var app = _BuildCookieApp(auth =>
        {
            auth.AddRefreshTokenCookie(options =>
            {
                options.Name = defaultName;
                options.Path = defaultPath;
            });
            auth.AddRefreshTokenCookie("admin", options =>
            {
                options.Name = adminName;
                options.Path = adminPath;
            });
        });

        var act = () => app.StartAsync(AbortToken);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            $"*default refresh-token cookie*realm 'admin'*'{adminName}'*"
        );
    }

    [Fact]
    public async Task should_validate_realm_cookie_options_at_startup()
    {
        await using var app = _BuildCookieApp(auth =>
            auth.AddRefreshTokenCookie("admin", options => options.SameSite = SameSiteMode.None)
        );

        var act = () => app.StartAsync(AbortToken);

        (await act.Should().ThrowAsync<OptionsValidationException>()).Which.OptionsName.Should().Be("admin");
    }

    [Fact]
    public async Task should_register_realm_cookies_through_every_configuration_overload()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new("Cookie:Name", "__Host-from_configuration")])
            .Build();
        await using var app = _BuildCookieApp(auth =>
        {
            // Configuring one realm twice is one cookie, not a clash with itself.
            auth.AddRefreshTokenCookie("action", options => options.Name = "__Host-replaced");
            auth.AddRefreshTokenCookie("action", options => options.Name = "__Host-from_action");
            auth.AddRefreshTokenCookie("configuration", configuration.GetSection("Cookie"));
            auth.AddRefreshTokenCookie("services", (options, provider) =>
                options.Name = "__Host-from_" + provider.GetRequiredService<CookieNameSource>().Suffix
            );
        });
        app.MapPost("/write/{realm}", (string realm, HttpContext context, TimeProvider time) =>
        {
            var cookie = context.RequestServices.GetRequiredKeyedService<IRefreshTokenCookie>(realm);
            cookie.Write("token", _MakeCookieSession(time, null, TimeSpan.FromDays(1)));
        });
        await app.StartAsync(AbortToken);
        using var client = app.GetTestClient();

        foreach (var realm in new[] { "action", "configuration", "services" })
        {
            var response = await client.PostAsync($"https://api.example.com/write/{realm}", null, AbortToken);
            response.Headers.GetValues("Set-Cookie").Single().Should().StartWith($"__Host-from_{realm}=token;");
        }

        app.Services.GetService<IRefreshTokenCookie>().Should().BeNull("only realm cookies were registered");
    }

    [Fact]
    public async Task should_extract_jwt_from_query_string_only_on_configured_path_prefixes()
    {
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s =>
            {
                s.ActiveKeyId = "v1";
                s.Pepper = "transport-session-pepper-at-least-32-chars-long-01";
            });
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.transport.test";
                j.Audiences = ["transport-api"];
                j.AddRsaPemKey("rsa-1", rsaPem);
            });
            auth.AddAspNetCore(o =>
            {
                o.Transport.TokenSources = JwtTokenSources.Header | JwtTokenSources.QueryString;
                o.Transport.QueryPathPrefixes = ["/hubs"];
            });
        });
        builder.Services.AddAuthentication().AddHeadlessJwtBearer();
        builder.Services.AddAuthorization();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/hubs/notifications", [Authorize] () => Results.Ok(new { ok = true }));
        app.MapGet("/api/orders", [Authorize] () => Results.Ok(new { ok = true }));
        await app.StartAsync(AbortToken);

        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "user-hub-1",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );

        using var client = app.GetTestClient();

        // 1. Query string works on configured /hubs prefix.
        var hubOk = await client.GetAsync($"/hubs/notifications?access_token={issued.AccessToken.Token}", AbortToken);
        hubOk.StatusCode.Should().Be(HttpStatusCode.OK);

        // 2. Query string is REFUSED on non-whitelisted /api path.
        var apiQueryDenied = await client.GetAsync($"/api/orders?access_token={issued.AccessToken.Token}", AbortToken);
        apiQueryDenied.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // 3. Authorization header still works on /api path.
        using var headerReq = new HttpRequestMessage(HttpMethod.Get, "/api/orders");
        headerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.AccessToken.Token);
        (await client.SendAsync(headerReq, AbortToken)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 4. Opaque Origin: null is rejected even when a permissive IsOriginAllowed predicate returns true.
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Scheme = "https";
        httpContext.Request.Host = new HostString("api.example.com");
        httpContext.Request.Headers.Origin = "null";
        SameOriginRequestValidator
            .IsSameOrigin(httpContext.Request, new SameOriginOptions { IsOriginAllowed = static _ => true })
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_not_fall_back_to_authorization_header_when_query_only_and_custom_handler_sets_empty_token()
    {
        using var rsa = RSA.Create(2048);
        var rsaPem = rsa.ExportPkcs8PrivateKeyPem();
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 20, 12, 0, 0, TimeSpan.Zero));

        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(clock);
        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.UseInMemory();
            auth.AddSessions(s =>
            {
                s.ActiveKeyId = "v1";
                s.Pepper = "transport-query-only-pepper-at-least-32-chars-001";
            });
            auth.AddJwtTokens(j =>
            {
                j.Issuer = "https://auth.queryonly.test";
                j.Audiences = ["queryonly-api"];
                j.AddRsaPemKey("rsa-1", rsaPem);
            });
            auth.AddAspNetCore(o =>
            {
                o.Transport.TokenSources = JwtTokenSources.QueryString;
                o.Transport.QueryPathPrefixes = ["/hubs"];
            });
        });
        builder
            .Services.AddAuthentication()
            .AddHeadlessJwtBearer(configureOptions: jwt =>
            {
                jwt.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        // Simulate a custom handler setting empty string instead of null.
                        context.Token = string.Empty;
                        return Task.CompletedTask;
                    },
                };
            });
        builder.Services.AddAuthorization();

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/hubs/stream", [Authorize] () => Results.Ok(new { ok = true }));
        await app.StartAsync(AbortToken);

        await using var scope = app.Services.CreateAsyncScope();
        var sessions = scope.ServiceProvider.GetRequiredService<ISessionManager>();
        var issued = await sessions.IssueAsync(
            new SessionIssueRequest
            {
                Subject = new VerifiedSubject
                {
                    SubjectId = "user-qonly-1",
                    Proofs =
                    [
                        new AuthenticationMethodProof
                        {
                            Method = AuthenticationMethodNames.Password,
                            AssuranceLevel = AssuranceLevel.Aal1,
                            ProvedAt = clock.GetUtcNow(),
                        },
                    ],
                },
            },
            AbortToken
        );

        using var client = app.GetTestClient();

        // Authorization header must NOT authenticate when QueryString-only is configured, even after Token = "".
        using var headerReq = new HttpRequestMessage(HttpMethod.Get, "/hubs/stream");
        headerReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", issued.AccessToken.Token);
        (await client.SendAsync(headerReq, AbortToken)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);

        // Query string on /hubs still authenticates.
        var queryResp = await client.GetAsync($"/hubs/stream?access_token={issued.AccessToken.Token}", AbortToken);
        queryResp.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("__host-session")]
    [InlineData("__HOST-session")]
    [InlineData("__HoSt-session")]
    public async Task should_reject_case_varied_host_prefix_cookies_with_custom_path_or_domain_at_startup(string name)
    {
        await using var pathApp = _BuildCookieApp(auth =>
            auth.AddRefreshTokenCookie(options =>
            {
                options.Name = name;
                options.Path = "/auth/refresh";
            })
        );
        await using var domainApp = _BuildCookieApp(auth =>
            auth.AddRefreshTokenCookie(options =>
            {
                options.Name = name;
                options.Domain = "example.com";
            })
        );

        var pathAct = () => pathApp.StartAsync(AbortToken);
        var domainAct = () => domainApp.StartAsync(AbortToken);

        await pathAct.Should().ThrowAsync<OptionsValidationException>();
        await domainAct.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public void should_validate_cookie_same_origin_and_jwt_transport_options()
    {
        var cookieValidator = new RefreshTokenCookieOptionsValidator();
        cookieValidator.Validate(new RefreshTokenCookieOptions()).IsValid.Should().BeTrue();
        cookieValidator
            .Validate(new RefreshTokenCookieOptions { Name = "__Host-session", Path = "/auth" })
            .IsValid.Should()
            .BeFalse();
        cookieValidator
            .Validate(new RefreshTokenCookieOptions { Name = "__Host-session", Domain = "example.com" })
            .IsValid.Should()
            .BeFalse();
        cookieValidator
            .Validate(
                new RefreshTokenCookieOptions
                {
                    Name = "__Secure-session",
                    Path = "/auth",
                    SameSite = SameSiteMode.Lax,
                }
            )
            .IsValid.Should()
            .BeTrue();
        cookieValidator
            .Validate(new RefreshTokenCookieOptions { SameSite = SameSiteMode.None })
            .IsValid.Should()
            .BeFalse();
        cookieValidator.Validate(new RefreshTokenCookieOptions { Name = "bad cookie name" }).IsValid.Should().BeFalse();

        var sameOriginValidator = new SameOriginOptionsValidator();
        sameOriginValidator
            .Validate(
                new SameOriginOptions
                {
                    AllowedOrigins = ["https://app.example.com", "http://localhost:3000"],
                    RequiredHeaderName = "X-Requested-With",
                }
            )
            .IsValid.Should()
            .BeTrue();
        sameOriginValidator
            .Validate(new SameOriginOptions { AllowedOrigins = ["https://app.example.com/"] })
            .IsValid.Should()
            .BeFalse();
        sameOriginValidator
            .Validate(new SameOriginOptions { AllowedOrigins = ["https://app.example.com:443"] })
            .IsValid.Should()
            .BeFalse();
        sameOriginValidator
            .Validate(new SameOriginOptions { AllowedOrigins = ["capacitor://localhost"] })
            .IsValid.Should()
            .BeFalse();
        sameOriginValidator
            .Validate(new SameOriginOptions { RequiredHeaderName = "Bad Header" })
            .IsValid.Should()
            .BeFalse();

        var transportValidator = new JwtTransportOptionsValidator();
        transportValidator.Validate(new JwtTransportOptions()).IsValid.Should().BeTrue();
        transportValidator
            .Validate(new JwtTransportOptions { TokenSources = JwtTokenSources.None })
            .IsValid.Should()
            .BeFalse();
        transportValidator
            .Validate(new JwtTransportOptions { TokenSources = JwtTokenSources.QueryString })
            .IsValid.Should()
            .BeFalse();
        transportValidator
            .Validate(
                new JwtTransportOptions
                {
                    TokenSources = JwtTokenSources.Header | JwtTokenSources.QueryString,
                    QueryPathPrefixes = ["/"],
                }
            )
            .IsValid.Should()
            .BeFalse();
        transportValidator
            .Validate(
                new JwtTransportOptions
                {
                    TokenSources = JwtTokenSources.Header | JwtTokenSources.QueryString,
                    QueryPathPrefixes = ["/hubs"],
                }
            )
            .IsValid.Should()
            .BeTrue();
    }

    [Theory]
    [InlineData("https://@app.example.com", "user info")]
    [InlineData("https://@app.example.com:8443", "user info")]
    [InlineData("https://:@app.example.com", "user info")]
    [InlineData("capacitor://@localhost", "user info")]
    [InlineData("https://user:pass@app.example.com", "user info")]
    [InlineData("https://example.com\\@evil.com", "absolute origin")]
    [InlineData("https://app.example.com\\", "absolute origin")]
    [InlineData("https://app.example.com\\foo", "absolute origin")]
    [InlineData("capacitor://localhost\\foo", "absolute origin")]
    [InlineData("https://app.example.com/\\", "path")]
    [InlineData("https://app.example.com/@user", "path")]
    [InlineData("https:///app.example.com", "absolute origin")]
    [InlineData("https:\\\\app.example.com/://foo", "absolute origin")]
    [InlineData("https:/\\app.example.com/://foo", "absolute origin")]
    [InlineData("https:\\//example.com", "absolute origin")]
    [InlineData("https://app.example.com:", "default port")]
    [InlineData("http://[::1]:", "default port")]
    [InlineData("http://[::1]:80", "default port")]
    [InlineData("https://[::1]:443", "default port")]
    [InlineData("https://app.example.com?user=@host", "query")]
    [InlineData("https://app.example.com?", "query")]
    [InlineData("https://app.example.com#user=@host", "fragment")]
    [InlineData("https://app.example.com#", "fragment")]
    public void should_reject_malformed_userinfo_and_backslash_origins_in_http_syntax_and_same_origin_options(
        string origin,
        string expectedReason
    )
    {
        HttpSyntax.DescribeOriginProblem(origin).Should().NotBeNull().And.Contain(expectedReason);

        var validator = new SameOriginOptionsValidator();
        var result = validator.Validate(new SameOriginOptions { AllowedOrigins = [origin] });

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle().Which.ErrorMessage.Should().Contain(expectedReason);
    }

    [Theory]
    [InlineData("https://app.example.com")]
    [InlineData("HTTPS://app.example.com")]
    [InlineData("http://localhost:5173")]
    [InlineData("http://[::1]:5173")]
    [InlineData("http://[::1]")]
    [InlineData("capacitor://localhost")]
    public void should_accept_bare_serialized_origins_in_http_syntax(string origin)
    {
        HttpSyntax.DescribeOriginProblem(origin).Should().BeNull();
    }

    [Theory]
    [InlineData("https://@app.example.com")]
    [InlineData("https://@app.example.com:8443")]
    [InlineData("https://example.com\\@evil.com")]
    [InlineData("https://app.example.com\\foo")]
    [InlineData("https://app.example.com\\")]
    [InlineData("https:\\\\app.example.com/://foo")]
    [InlineData("https:/\\app.example.com/://foo")]
    [InlineData("https:\\//example.com")]
    public async Task should_reject_malformed_origin_headers_on_mvc_and_minimal_api_even_with_permissive_predicate(
        string malformedOrigin
    )
    {
        var predicateCalled = false;
        await using var app = await _BuildSameOriginAppAsync(
            configureSameOrigin: options =>
            {
                options.IsOriginAllowed = _ =>
                {
                    predicateCalled = true;
                    return true;
                };
            },
            registerProblemDetailsCreator: true
        );
        using var client = app.GetTestClient();

        foreach (var route in new[] { "/mvc-csrf/refresh", "/minimal-csrf/refresh" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"https://api.example.com{route}");
            request.Headers.TryAddWithoutValidation("Origin", malformedOrigin);
            request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");

            var response = await client.SendAsync(request, AbortToken);

            response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        }

        predicateCalled.Should().BeFalse();
    }

    private sealed record CookieNameSource(string Suffix);

    private static WebApplication _BuildCookieApp(Action<HeadlessAuthenticationSetupBuilder> configure)
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton(new CookieNameSource("services"));
        builder.Services.AddHeadlessAuthentication(configure);
        return builder.Build();
    }

    private static void _MapSessionEndpoints(WebApplication app, string? realm, string prefix)
    {
        IRefreshTokenCookie getCookie(HttpContext context) =>
            realm is null
                ? context.RequestServices.GetRequiredService<IRefreshTokenCookie>()
                : context.RequestServices.GetRequiredKeyedService<IRefreshTokenCookie>(realm);

        app.MapPost(prefix + "/sign-in", async (HttpContext context, ISessionManager sessions, TimeProvider time) =>
        {
            var issued = await sessions.IssueAsync(
                new SessionIssueRequest
                {
                    Realm = realm,
                    Subject = new VerifiedSubject
                    {
                        SubjectId = "user-1",
                        Proofs =
                        [
                            new AuthenticationMethodProof
                            {
                                Method = AuthenticationMethodNames.Password,
                                AssuranceLevel = AssuranceLevel.Aal1,
                                ProvedAt = time.GetUtcNow(),
                            },
                        ],
                    },
                },
                context.RequestAborted
            );
            getCookie(context).Write(issued.RefreshToken, issued.Session, persistent: false);
        });
        app.MapPost(prefix + "/refresh", async (HttpContext context, ISessionManager sessions) =>
        {
            var cookie = getCookie(context);
            var result = await sessions.RefreshAsync(
                new SessionRefreshRequest { RefreshToken = cookie.Read()!, Realm = realm },
                context.RequestAborted
            );

            if (!result.Succeeded)
            {
                return Results.Unauthorized();
            }

            cookie.Write(result.RefreshToken!, result.Session!, persistent: false);
            return Results.Ok();
        });
        app.MapPost(prefix + "/sign-out", (HttpContext context) => getCookie(context).Delete());
    }

    /// <summary>Posts with the jar's cookies, applies the response's cookies to the jar, and returns their names.</summary>
    private static async Task<List<string>> _PostAsBrowserAsync(
        HttpClient client,
        Dictionary<string, string> jar,
        string path
    )
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.example.com" + path);

        if (jar.Count > 0)
        {
            request.Headers.Add("Cookie", string.Join("; ", jar.Select(x => $"{x.Key}={x.Value}")));
        }

        using var response = await client.SendAsync(request, AbortToken);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var written = SetCookieHeaderValue.ParseList([.. response.Headers.GetValues("Set-Cookie")]);

        foreach (var cookie in written)
        {
            if (cookie.Value.Length == 0)
            {
                jar.Remove(cookie.Name.ToString());
            }
            else
            {
                jar[cookie.Name.ToString()] = cookie.Value.ToString();
            }
        }

        return [.. written.Select(x => x.Name.ToString())];
    }

    private static async Task<WebApplication> _BuildSameOriginAppAsync(
        Action<SameOriginOptions> configureSameOrigin,
        bool registerProblemDetailsCreator,
        IErrorDescriptionLocalizer? errorLocalizer = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();

        if (registerProblemDetailsCreator)
        {
            if (errorLocalizer is not null)
            {
                builder.Services.AddSingleton(errorLocalizer);
            }

            builder.Services.AddSingleton<
                Headless.Context.IBuildInformationAccessor,
                Headless.Context.BuildInformationAccessor
            >();
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddSingleton(TimeProvider.System);
            builder.Services.AddHeadlessProblemDetails();
        }

        builder.Services.AddHeadlessAuthentication(auth =>
        {
            auth.AddAspNetCore();
            auth.AddSameOriginGuard(configureSameOrigin);
        });
        builder.Services.AddControllers().AddApplicationPart(typeof(SameOriginTestController).Assembly);

        var app = builder.Build();
        app.MapControllers();
        app.MapPost("/minimal-csrf/refresh", () => Results.Ok(new { ok = true })).RequireSameOrigin();
        await app.StartAsync();
        return app;
    }

    private sealed class FixedErrorDescriptionLocalizer(string code, string localizedDescription)
        : IErrorDescriptionLocalizer
    {
        public string? Localize(Error error) =>
            string.Equals(error.Code, code, StringComparison.Ordinal) ? localizedDescription : null;
    }
}
