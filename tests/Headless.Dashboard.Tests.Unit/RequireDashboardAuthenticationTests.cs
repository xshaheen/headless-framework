// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Headless.Dashboard;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// <c>RequireDashboardAuthentication</c> on endpoints of a real host's endpoint routing, where the host's own
/// <c>UseAuthentication</c> and <c>UseAuthorization</c> evaluate the dashboard's scheme and policy.
/// </summary>
public sealed class RequireDashboardAuthenticationTests : TestBase
{
    private const string _Name = "dashboard-a";
    private const string _OtherName = "dashboard-b";
    private const string _Path = "/dashboard-a/api/data";
    private const string _OtherPath = "/dashboard-b/api/data";
    private const string _HostProbePath = "/host-probe";
    private const string _HandlerCategory = "Headless.Dashboard.DashboardAuthenticationHandler";
    private const string _PolicyCategory = "Headless.Dashboard.DashboardModeChangePolicy";

    private readonly RecordingLoggerProvider _logs = new();

    [Fact]
    public async Task signs_in_the_basic_user_when_the_credential_matches()
    {
        await using var app = await _StartSingleAsync(_Basic("admin", "pass"));
        using var client = app.GetTestClient();

        using var response = await _SendAsync(client, _Path, "Basic " + "admin:pass".ToBase64());

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("admin");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic YWRtaW46d3Jvbmc=")]
    [InlineData("Basic not-base64")]
    public async Task challenges_with_an_empty_401_when_the_basic_credential_is_missing_or_wrong(string? authorization)
    {
        await using var app = await _StartSingleAsync(_Basic("admin", "pass"));
        using var client = app.GetTestClient();

        using var response = await _SendAsync(client, _Path, authorization);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task authenticates_an_api_key_sent_as_a_bearer_token()
    {
        await using var app = await _StartSingleAsync(_ApiKey("secret"));
        using var client = app.GetTestClient();

        using var accepted = await _SendAsync(client, _Path, "Bearer secret");
        using var refused = await _SendAsync(client, _Path, "Bearer other");

        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadAsStringAsync(AbortToken)).Should().Be("api-user");
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task leaves_the_endpoint_open_when_the_mode_is_anonymous()
    {
        await using var app = await _StartSingleAsync(auth => auth.Mode = DashboardAuthenticationMode.Anonymous);
        using var client = app.GetTestClient();

        using var response = await _SendAsync(client, _Path, authorization: null);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("<anonymous>");
    }

    [Fact]
    public async Task opens_a_host_mode_endpoint_only_to_a_session_whose_user_passes_the_named_host_policy()
    {
        await using var app = await _StartHostModeAsync(TokenHandler.Policy);
        using var client = _HttpsClient(app);

        // The host's own credential does not open the endpoint; only the session exchanged for it does.
        (await _SendAsync(client, _Path, "Token operator")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _ExchangeAsync(client, "Token viewer")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var session = await _SessionAsync(client, "Token operator");

        using var response = await _SendAsync(client, _Path, authorization: null, cookie: session);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("operator");
    }

    [Fact]
    public async Task opens_a_host_mode_endpoint_to_a_session_under_the_host_default_policy_without_a_named_policy()
    {
        await using var app = await _StartHostModeAsync(policy: null);
        using var client = _HttpsClient(app);
        var session = await _SessionAsync(client, "Token viewer");

        (await _SendAsync(client, _Path, authorization: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _SendAsync(client, _Path, authorization: null, cookie: session))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task refuses_the_host_user_on_a_host_mode_endpoint_whose_auth_endpoints_are_not_mapped()
    {
        // Without the auth endpoints no session can be issued, and the host's own sign-in never stands in for one.
        await using var app = await _StartHostModeAsync(TokenHandler.Policy, mapAuthEndpoints: false);
        using var client = _HttpsClient(app);

        (await _SendAsync(client, _Path, "Token operator")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _ExchangeAsync(client, "Token operator")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task refuses_to_map_the_auth_endpoints_of_an_unregistered_name()
    {
        var act = () =>
            _StartAsync(
                services => services.AddDashboardAuthentication("registered", _ApiKey("secret")),
                endpoints => endpoints.MapGroup("/typo").MapDashboardAuthEndpoints("typo")
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'typo'*AddDashboardAuthentication*");
    }

    [Fact]
    public async Task adds_nothing_to_an_operator_action_outside_a_session_backed_host_mode()
    {
        // Basic and API key share one credential for viewing and operating, so the dashboard credential is enough.
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, _Basic("admin", "pass")),
            endpoints =>
                endpoints
                    .MapPost(_Path, _UserName)
                    .RequireDashboardAuthentication(_Name)
                    .RequireDashboardOperation(_Name)
        );
        using var client = app.GetTestClient();

        using var response = await _SendAsync(client, _Path, "Basic " + "admin:pass".ToBase64(), HttpMethod.Post);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("admin");
    }

    [Fact]
    public async Task neither_challenges_nor_logs_a_host_endpoint_when_the_dashboard_scheme_is_the_only_scheme()
    {
        // A host may make the dashboard scheme its default, so the host's UseAuthentication runs it on every request,
        // including requests that never reach the dashboard.
        await using var app = await _StartAsync(
            services =>
            {
                services.AddAuthentication(_Name);
                services.AddDashboardAuthentication(_Name, _Basic("admin", "pass"));
            },
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        using var probe = await _SendAsync(client, _HostProbePath, "Basic " + "admin:wrong".ToBase64());

        probe.StatusCode.Should().Be(HttpStatusCode.OK);
        (await probe.Content.ReadAsStringAsync(AbortToken)).Should().Be("host:<anonymous>");
        _logs.Entries.Should().NotContain(entry => entry.Category == _HandlerCategory);

        // The same credential on the dashboard's endpoint is checked and its failure logged once.
        (await _SendAsync(client, _Path, "Basic " + "admin:wrong".ToBase64()))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
        _FailureWarnings().Should().ContainSingle().Which.Should().Contain("/dashboard-a/api/data");
    }

    [Fact]
    public async Task checks_the_credential_when_the_host_authenticates_before_its_own_routing()
    {
        // A host that calls UseRouting itself gets the WebApplication's implicit UseAuthentication ahead of routing,
        // where the dashboard scheme, the host's only and so default scheme, sees no endpoint yet. The dashboard policy
        // asks again after routing and must get a fresh answer, not that first NoResult.
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, _Basic("admin", "pass")),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name),
            pipeline =>
            {
                pipeline.UseRouting();
                pipeline.UseAuthorization();
            }
        );
        using var client = app.GetTestClient();

        using var accepted = await _SendAsync(client, _Path, "Basic " + "admin:pass".ToBase64());
        using var refused = await _SendAsync(client, _Path, "Basic " + "admin:wrong".ToBase64());

        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadAsStringAsync(AbortToken)).Should().Be("admin");
        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _FailureWarnings().Should().ContainSingle();
    }

    [Fact]
    public async Task strips_line_breaks_from_the_logged_path_of_a_failed_request()
    {
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, _ApiKey("secret")),
            endpoints =>
                endpoints
                    .MapGet("/dashboard-a/api/{**rest}", (string rest) => rest)
                    .RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        (await _SendAsync(client, "/dashboard-a/api/x%0D%0Aforged", "Bearer wrong"))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);

        var message = _FailureWarnings().Should().ContainSingle().Subject;
        message.Should().Contain("/dashboard-a/api/xforged");
        message.Should().NotContain("\r").And.NotContain("\n");
    }

    [Fact]
    public async Task keeps_each_dashboards_credential_independent_in_one_host()
    {
        await using var app = await _StartAsync(
            services =>
            {
                services.AddDashboardAuthentication(_Name, _ApiKey("key-a"));
                services.AddDashboardAuthentication(_OtherName, _Basic("ops", "key-b"));
            },
            endpoints =>
            {
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                endpoints.MapGet(_OtherPath, _UserName).RequireDashboardAuthentication(_OtherName);
            }
        );
        using var client = app.GetTestClient();
        var basicB = "Basic " + "ops:key-b".ToBase64();

        (await _SendAsync(client, _Path, "Bearer key-a")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _SendAsync(client, _Path, basicB)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _SendAsync(client, _OtherPath, basicB)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _SendAsync(client, _OtherPath, "Bearer key-a")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task registers_the_scheme_and_policy_once_when_one_name_is_registered_twice()
    {
        await using var app = await _StartAsync(
            services =>
            {
                services.AddDashboardAuthentication(_Name, _ApiKey("secret"));
                services.AddDashboardAuthentication(_Name, _ApiKey("secret"));
            },
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        (await _SendAsync(client, _Path, "Bearer secret")).StatusCode.Should().Be(HttpStatusCode.OK);
        var schemes = await app.Services.GetRequiredService<IAuthenticationSchemeProvider>().GetAllSchemesAsync();
        schemes.Should().ContainSingle(scheme => scheme.Name == _Name);
    }

    [Fact]
    public async Task refuses_an_unauthenticated_hub_negotiate_before_signalr_and_accepts_the_access_token()
    {
        // SignalR adds a connection to Clients.All before the hub's OnConnectedAsync can reject it, so the hub endpoint
        // itself must refuse a client without the credential.
        await using var app = await _StartAsync(
            services =>
            {
                services.AddSignalR();
                services.AddDashboardAuthentication(_Name, _ApiKey("secret"));
            },
            endpoints => endpoints.MapHub<Hub>("/dashboard-a/hub").RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        using var refused = await _SendAsync(
            client,
            "/dashboard-a/hub/negotiate?negotiateVersion=1",
            authorization: null,
            HttpMethod.Post
        );
        using var accepted = await _SendAsync(
            client,
            "/dashboard-a/hub/negotiate?negotiateVersion=1&access_token=secret",
            authorization: null,
            HttpMethod.Post
        );

        refused.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        (await accepted.Content.ReadAsStringAsync(AbortToken)).Should().Contain("connectionToken");
    }

    [Fact]
    public async Task reads_the_mode_bound_from_configuration_when_the_host_builds_its_endpoints()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Mode"] = "ApiKey", ["ApiKey"] = "secret" }
            )
            .Build();
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        (await _SendAsync(client, _Path, authorization: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await _SendAsync(client, _Path, "Bearer secret")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(DashboardAuthenticationMode.Anonymous, DashboardAuthenticationMode.Basic)]
    [InlineData(DashboardAuthenticationMode.Basic, DashboardAuthenticationMode.Anonymous)]
    [InlineData(DashboardAuthenticationMode.Basic, DashboardAuthenticationMode.ApiKey)]
    [InlineData(DashboardAuthenticationMode.Basic, DashboardAuthenticationMode.Host)]
    [InlineData(DashboardAuthenticationMode.ApiKey, DashboardAuthenticationMode.Basic)]
    [InlineData(DashboardAuthenticationMode.Host, DashboardAuthenticationMode.Anonymous)]
    [InlineData(DashboardAuthenticationMode.Host, DashboardAuthenticationMode.Basic)]
    public async Task answers_no_request_while_the_mode_differs_from_the_one_the_host_started_with(
        DashboardAuthenticationMode started,
        DashboardAuthenticationMode changed
    )
    {
        var configuration = _ValidInEveryMode(started);
        await using var app = await _StartAsync(
            services =>
            {
                services.AddSignalR();
                _AddHostSignIn(services);
                // A host policy for every endpoint without a rule must not answer in the dashboard's place.
                services
                    .AddAuthorizationBuilder()
                    .SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
                services.AddDashboardAuthentication(_Name, configuration);
            },
            endpoints =>
            {
                endpoints.MapGroup("/dashboard-a").MapDashboardAuthEndpoints(_Name);
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                endpoints
                    .MapPost(_Path, _UserName)
                    .RequireDashboardAuthentication(_Name)
                    .RequireDashboardOperation(_Name);
                endpoints.MapHub<Hub>("/dashboard-a/hub").RequireDashboardAuthentication(_Name);
            }
        );
        using var client = _HttpsClient(app);
        // Host mode opens the dashboard only to a session, and no other mode issues one.
        var session =
            started is DashboardAuthenticationMode.Host ? await _SessionAsync(client, "Token operator") : null;
        var atStart = await _AnswersToEveryCallerAsync(client, session);

        _SwitchMode(configuration, changed);
        var afterTheChange = await _AnswersToEveryCallerAsync(client, session);
        _SwitchMode(configuration, started);
        var afterTheMoveBack = await _AnswersToEveryCallerAsync(client, session);

        atStart
            .Should()
            .Contain(answer =>
                answer.StartsWith($"GET {_Path} ", StringComparison.Ordinal)
                && answer.EndsWith(": 200", StringComparison.Ordinal)
            );
        afterTheChange.Should().OnlyContain(answer => answer.EndsWith(": 503", StringComparison.Ordinal));
        afterTheMoveBack.Should().Equal(atStart);
    }

    [Fact]
    public async Task keeps_the_rule_of_the_start_mode_on_endpoints_built_again_after_the_mode_changed()
    {
        // Routing builds every endpoint again when any data source of the host changes, as a reverse proxy's reload
        // does. A rule built from the changed mode would leave the dashboard open once the old mode is back.
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        using var hostEndpoints = new ChangingEndpointDataSource();
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints =>
            {
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                ((IEndpointRouteBuilder)endpoints).DataSources.Add(hostEndpoints);
            }
        );
        using var client = app.GetTestClient();
        var readsAtStart = hostEndpoints.Reads;

        _SwitchMode(configuration, DashboardAuthenticationMode.Anonymous);
        hostEndpoints.RaiseChanged();

        (await _SendAsync(client, _Path, authorization: null))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);
        hostEndpoints.Reads.Should().BeGreaterThan(readsAtStart);

        _SwitchMode(configuration, DashboardAuthenticationMode.Basic);

        (await _SendAsync(client, _Path, authorization: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task answers_no_sign_in_request_when_the_mode_changed_before_the_first_one()
    {
        // The auth endpoints carry no access rule, so no endpoint of this host reads the mode while the host starts.
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => endpoints.MapGroup("/dashboard-a").MapDashboardAuthEndpoints(_Name)
        );
        using var client = app.GetTestClient();

        _SwitchMode(configuration, DashboardAuthenticationMode.Anonymous);

        (await _SendAsync(client, "/dashboard-a/api/auth/info", authorization: null))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task keeps_the_rule_of_the_start_mode_on_an_endpoint_first_published_after_the_mode_changed()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        using var hostEndpoints = new ChangingEndpointDataSource();
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => ((IEndpointRouteBuilder)endpoints).DataSources.Add(hostEndpoints)
        );
        using var client = app.GetTestClient();

        _SwitchMode(configuration, DashboardAuthenticationMode.Anonymous);
        app.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
        hostEndpoints.RaiseChanged();

        (await _SendAsync(client, _Path, authorization: null))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);

        _SwitchMode(configuration, DashboardAuthenticationMode.Basic);

        (await _SendAsync(client, _Path, authorization: null)).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task answers_no_request_that_another_policy_sends_to_an_endpoint_of_the_changed_dashboard()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        await using var app = await _StartAsync(
            services =>
            {
                services.AddDashboardAuthentication(_Name, configuration);
                services.AddSingleton<MatcherPolicy, ForwardedRoutePolicy>();
            },
            endpoints =>
            {
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                endpoints.MapGet("/forwarded", () => "never runs").WithMetadata(new ForwardedRoute());
            }
        );
        using var client = app.GetTestClient();
        using var atStart = await _SendAsync(client, "/forwarded", "Basic " + "admin:pass".ToBase64());

        _SwitchMode(configuration, DashboardAuthenticationMode.Anonymous);
        using var afterTheChange = await _SendAsync(client, "/forwarded", authorization: null);

        (await atStart.Content.ReadAsStringAsync(AbortToken)).Should().Be("admin");
        afterTheChange.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
    }

    [Fact]
    public async Task refuses_only_the_endpoints_that_action_constraints_choose()
    {
        // MVC compares the constraints of equal matches later than other policies choose. A refusal put in before that
        // has none to compare, so the request would fail with an error for two equal matches.
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Anonymous);
        await using var app = await _StartAsync(
            services =>
            {
                services.AddDashboardAuthentication(_Name, configuration);
                services
                    .AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new VersionedControllerProvider())
                    );
            },
            endpoints =>
            {
                endpoints.MapControllers().RequireDashboardAuthentication(_Name);
                endpoints.MapGet(_Path, () => "host");
            }
        );
        using var client = app.GetTestClient();
        (await client.GetStringAsync(_Path + "?version=1", AbortToken)).Should().Be("first");
        (await client.GetStringAsync(_Path + "?version=2", AbortToken)).Should().Be("second");

        _SwitchMode(configuration, DashboardAuthenticationMode.Basic);

        (await _SendAsync(client, _Path + "?version=1", authorization: null))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);
        (await _SendAsync(client, _Path + "?version=2", authorization: null))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);
        (await client.GetStringAsync(_Path, AbortToken)).Should().Be("host");
    }

    [Fact]
    public async Task keeps_serving_a_host_page_that_outranks_the_catch_all_of_a_changed_dashboard()
    {
        // Routing finds both endpoints for the page's path and takes the page, so the dashboard has no say in it.
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Anonymous);
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints =>
            {
                endpoints.MapGet("/dashboard-a/{**rest}", (string rest) => rest).RequireDashboardAuthentication(_Name);
                endpoints.MapGet("/dashboard-a/health", () => "healthy");
            }
        );
        using var client = app.GetTestClient();

        _SwitchMode(configuration, DashboardAuthenticationMode.ApiKey);

        (await client.GetStringAsync("/dashboard-a/health", AbortToken)).Should().Be("healthy");
        _logs.Entries.Should().NotContain(entry => entry.Category == _PolicyCategory);
        (await _SendAsync(client, "/dashboard-a/runs", "Bearer secret"))
            .StatusCode.Should()
            .Be(HttpStatusCode.ServiceUnavailable);

        configuration["ApiKey"] = "";
        configuration.Invoking(root => root.Reload()).Should().Throw<AggregateException>();

        (await client.GetStringAsync("/dashboard-a/health", AbortToken)).Should().Be("healthy");
    }

    [Fact]
    public async Task fails_every_request_when_the_changed_mode_lacks_its_settings()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Mode"] = nameof(DashboardAuthenticationMode.Anonymous),
                }
            )
            .Build();
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();
        (await _SendAsync(client, _Path, authorization: null)).StatusCode.Should().Be(HttpStatusCode.OK);

        var reload = () => _SwitchMode(configuration, DashboardAuthenticationMode.Basic);
        var request = () => client.GetAsync(_Path, AbortToken);

        reload.Should().Throw<AggregateException>().WithInnerException<OptionsValidationException>();
        await request.Should().ThrowAsync<OptionsValidationException>();
    }

    [Fact]
    public async Task asks_for_a_restart_without_naming_the_modes_and_logs_them_when_the_mode_changed()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();
        _SwitchMode(configuration, DashboardAuthenticationMode.ApiKey);

        using var response = await _SendAsync(client, _Path, authorization: null);

        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");
        (await response.Content.ReadAsStringAsync(AbortToken))
            .Should()
            .Contain("Restart the host")
            .And.NotContainAny("Basic", "ApiKey");
        _logs
            .Entries.Should()
            .ContainSingle(entry => entry.Category == _PolicyCategory)
            .Which.Message.Should()
            .Contain("'dashboard-a' changed from Basic to ApiKey");
    }

    [Fact]
    public async Task keeps_serving_the_host_and_its_other_dashboard_when_one_dashboards_mode_changed()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        await using var app = await _StartAsync(
            services =>
            {
                services.AddDashboardAuthentication(_Name, configuration);
                services.AddDashboardAuthentication(_OtherName, _ApiKey("secret"));
            },
            endpoints =>
            {
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                endpoints.MapGet(_OtherPath, _UserName).RequireDashboardAuthentication(_OtherName);
            }
        );
        using var client = app.GetTestClient();

        _SwitchMode(configuration, DashboardAuthenticationMode.ApiKey);

        (await _SendAsync(client, _Path, "Bearer secret")).StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        (await _SendAsync(client, _OtherPath, "Bearer secret")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await _SendAsync(client, _HostProbePath, authorization: null)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task checks_a_changed_credential_at_once_when_the_mode_stays_the_same()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Basic);
        await using var app = await _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configuration),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
        using var client = app.GetTestClient();

        configuration["BasicCredentials"] = "admin:changed".ToBase64();
        configuration.Reload();

        (await _SendAsync(client, _Path, "Basic " + "admin:pass".ToBase64()))
            .StatusCode.Should()
            .Be(HttpStatusCode.Unauthorized);
        (await _SendAsync(client, _Path, "Basic " + "admin:changed".ToBase64()))
            .StatusCode.Should()
            .Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task checks_a_changed_host_policy_at_once_when_the_mode_stays_the_same()
    {
        var configuration = _ValidInEveryMode(DashboardAuthenticationMode.Host);
        configuration["Host:ViewPolicy"] = null;
        await using var app = await _StartAsync(
            services =>
            {
                _AddHostSignIn(services);
                services.AddDashboardAuthentication(_Name, configuration);
            },
            endpoints =>
            {
                endpoints.MapGroup("/dashboard-a").MapDashboardAuthEndpoints(_Name);
                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
                endpoints
                    .MapPost(_Path, _UserName)
                    .RequireDashboardAuthentication(_Name)
                    .RequireDashboardOperation(_Name);
            }
        );
        using var client = _HttpsClient(app);
        var session = await _SessionAsync(client, "Token viewer");
        (await _ViewAndOperateAsync(client, session)).Should().Equal(HttpStatusCode.OK, HttpStatusCode.OK);

        configuration["Host:OperatePolicy"] = TokenHandler.Policy;
        configuration.Reload();
        (await _ViewAndOperateAsync(client, session)).Should().Equal(HttpStatusCode.OK, HttpStatusCode.Forbidden);

        configuration["Host:ViewPolicy"] = TokenHandler.Policy;
        configuration.Reload();
        (await _ViewAndOperateAsync(client, session))
            .Should()
            .Equal(HttpStatusCode.Forbidden, HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task refuses_to_build_an_endpoint_for_an_unregistered_name()
    {
        // No validator runs for a name nothing configured, so the endpoint itself must refuse to be built.
        // The host's authorization builds its endpoints while the pipeline is built, so the host never starts.
        var act = () =>
            _StartAsync(
                services => services.AddDashboardAuthentication("registered", _ApiKey("secret")),
                endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication("typo")
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'typo'*AddDashboardAuthentication*");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void rejects_a_blank_authentication_name(string name)
    {
        var builder = Substitute.For<IEndpointConventionBuilder>();

        var act = () => builder.RequireDashboardAuthentication(name);

        act.Should().Throw<ArgumentException>();
    }

    private Task<WebApplication> _StartSingleAsync(Action<DashboardAuthenticationOptions> configure)
    {
        return _StartAsync(
            services => services.AddDashboardAuthentication(_Name, configure),
            endpoints => endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name)
        );
    }

    private Task<WebApplication> _StartHostModeAsync(string? policy, bool mapAuthEndpoints = true)
    {
        return _StartAsync(
            services =>
            {
                _AddHostSignIn(services);
                services.AddDashboardAuthentication(_Name, auth =>
                {
                    auth.Mode = DashboardAuthenticationMode.Host;
                    auth.Host.ViewPolicy = policy;
                });
            },
            endpoints =>
            {
                if (mapAuthEndpoints)
                {
                    endpoints.MapGroup("/dashboard-a").MapDashboardAuthEndpoints(_Name);
                }

                endpoints.MapGet(_Path, _UserName).RequireDashboardAuthentication(_Name);
            }
        );
    }

    private static void _AddHostSignIn(IServiceCollection services)
    {
        services
            .AddAuthentication(TokenHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TokenHandler>(TokenHandler.SchemeName, _ => { });
        services.AddAuthorizationBuilder().AddPolicy(TokenHandler.Policy, builder => builder.RequireRole("operator"));
    }

    /// <summary>The dashboard's settings for every mode at once, so a reload can change nothing but the mode.</summary>
    private static IConfigurationRoot _ValidInEveryMode(DashboardAuthenticationMode mode)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Mode"] = mode.ToString(),
                    ["BasicCredentials"] = "admin:pass".ToBase64(),
                    ["ApiKey"] = "secret",
                    ["Host:ViewPolicy"] = TokenHandler.Policy,
                }
            )
            .Build();
    }

    private static void _SwitchMode(IConfigurationRoot configuration, DashboardAuthenticationMode mode)
    {
        configuration["Mode"] = mode.ToString();
        configuration.Reload();
    }

    /// <summary>Sends every kind of caller to every kind of dashboard endpoint and returns one line per answer.</summary>
    private async Task<List<string>> _AnswersToEveryCallerAsync(HttpClient client, string? session)
    {
        (HttpMethod Method, string Path)[] endpoints =
        [
            (HttpMethod.Get, _Path),
            (HttpMethod.Post, _Path),
            (HttpMethod.Post, "/dashboard-a/hub/negotiate?negotiateVersion=1"),
            (HttpMethod.Get, "/dashboard-a/api/auth/info"),
            (HttpMethod.Post, "/dashboard-a/api/auth/session"),
            (HttpMethod.Post, "/dashboard-a/api/auth/sign-out"),
            (HttpMethod.Get, "/dashboard-a/auth/sign-in"),
        ];
        string?[] callers =
        [
            null,
            "Basic " + "admin:pass".ToBase64(),
            "Bearer secret",
            "Token viewer",
            "Token operator",
        ];
        var answers = new List<string>();

        foreach (var (method, path) in endpoints)
        {
            foreach (var caller in callers)
            {
                using var response = await _SendAsync(client, path, caller, method);
                answers.Add($"{method} {path} from '{caller ?? "nobody"}': {(int)response.StatusCode}");
            }

            using var toSession = await _SendAsync(client, path, authorization: null, method, session);
            answers.Add($"{method} {path} from the session: {(int)toSession.StatusCode}");
        }

        return answers;
    }

    private async Task<HttpStatusCode[]> _ViewAndOperateAsync(HttpClient client, string session)
    {
        using var view = await _SendAsync(client, _Path, authorization: null, HttpMethod.Get, session);
        using var operate = await _SendAsync(client, _Path, authorization: null, HttpMethod.Post, session);

        return [view.StatusCode, operate.StatusCode];
    }

    private static HttpClient _HttpsClient(WebApplication app)
    {
        var client = app.GetTestClient();
        // The session cookie is Secure, so the cookie handler issues and reads it only on an https request.
        client.BaseAddress = new Uri("https://localhost");
        return client;
    }

    private async Task<HttpResponseMessage> _ExchangeAsync(HttpClient client, string hostCredential)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            new Uri("/dashboard-a/api/auth/session", UriKind.Relative)
        );
        request.Headers.TryAddWithoutValidation("Authorization", hostCredential);
        request.Headers.TryAddWithoutValidation("X-Requested-With", "XMLHttpRequest");

        return await client.SendAsync(request, AbortToken);
    }

    /// <summary>Exchanges <paramref name="hostCredential"/> for a session and returns its cookie as a request header value.</summary>
    private async Task<string> _SessionAsync(HttpClient client, string hostCredential)
    {
        using var response = await _ExchangeAsync(client, hostCredential);
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        return response.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
    }

    private async Task<WebApplication> _StartAsync(
        Action<IServiceCollection> configureServices,
        Action<WebApplication> mapEndpoints,
        Action<WebApplication>? configurePipeline = null
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(_logs);
        configureServices(builder.Services);

        var app = builder.Build();
        (
            configurePipeline
            ?? (
                pipeline =>
                {
                    pipeline.UseAuthentication();
                    pipeline.UseAuthorization();
                }
            )
        )(app);
        app.MapGet(_HostProbePath, (HttpContext context) => "host:" + _NameOf(context));
        mapEndpoints(app);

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

    // The base AuthenticationHandler writes its own Information entries under the same category.
    private string[] _FailureWarnings()
    {
        return
        [
            .. _logs
                .Entries.Where(entry =>
                    string.Equals(entry.Category, _HandlerCategory, StringComparison.Ordinal)
                    && entry.Level == LogLevel.Warning
                )
                .Select(entry => entry.Message),
        ];
    }

    private static string _UserName(HttpContext context) => _NameOf(context);

    private static string _NameOf(HttpContext context)
    {
        return context.User.Identity is { IsAuthenticated: true, Name: { } name } ? name : "<anonymous>";
    }

    private static Action<DashboardAuthenticationOptions> _Basic(string username, string password)
    {
        return auth =>
        {
            auth.Mode = DashboardAuthenticationMode.Basic;
            auth.BasicCredentials = $"{username}:{password}".ToBase64();
        };
    }

    private static Action<DashboardAuthenticationOptions> _ApiKey(string key)
    {
        return auth =>
        {
            auth.Mode = DashboardAuthenticationMode.ApiKey;
            auth.ApiKey = key;
        };
    }

    private async Task<HttpResponseMessage> _SendAsync(
        HttpClient client,
        string path,
        string? authorization,
        HttpMethod? method = null,
        string? cookie = null
    )
    {
        using var request = new HttpRequestMessage(method ?? HttpMethod.Get, new Uri(path, UriKind.Relative));
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        if (cookie is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", cookie);
        }

        return await client.SendAsync(request, AbortToken);
    }

    /// <summary>
    /// Signs in <c>Authorization: Token &lt;role&gt;</c> as a user named for, and in, that role.
    /// </summary>
    private sealed class TokenHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder
    ) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        public const string SchemeName = "Token";
        public const string Policy = "Operators";

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Token ", StringComparison.Ordinal))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var role = header["Token ".Length..];
            var identity = new ClaimsIdentity([new(ClaimTypes.Name, role), new(ClaimTypes.Role, role)], SchemeName);

            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new(identity), SchemeName)));
        }
    }

    private sealed class ForwardedRoute : IDynamicEndpointMetadata
    {
        public bool IsDynamic => true;
    }

    /// <summary>
    /// Sends the request of a <see cref="ForwardedRoute"/> to the dashboard's endpoint while routing chooses, the way a
    /// dynamic page or controller route picks its endpoint for each request.
    /// </summary>
    private sealed class ForwardedRoutePolicy(EndpointDataSource host) : MatcherPolicy, IEndpointSelectorPolicy
    {
        // As late as a policy can run and still leave the last word to the dashboard's.
        public override int Order => int.MaxValue - 1;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
        {
            return endpoints.Any(endpoint => endpoint.Metadata.GetMetadata<ForwardedRoute>() is not null);
        }

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            var target = host
                .Endpoints.OfType<RouteEndpoint>()
                .Single(endpoint => string.Equals(endpoint.RoutePattern.RawText, _Path, StringComparison.Ordinal));
            candidates.ReplaceEndpoint(0, target, candidates[0].Values);

            return Task.CompletedTask;
        }
    }

    // MVC finds no nested controller by itself, so only the test that adds this provider maps it.
    private sealed class VersionedControllerProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature)
        {
            feature.Controllers.Add(typeof(VersionedController).GetTypeInfo());
        }
    }

    public sealed class VersionedController : ControllerBase
    {
        [HttpGet(_Path)]
        [Version("1")]
        public string First() => "first";

        [HttpGet(_Path)]
        [Version("2")]
        public string Second() => "second";
    }

    [AttributeUsage(AttributeTargets.Method)]
    private sealed class VersionAttribute(string version) : Attribute, IActionConstraint
    {
        public int Order => 0;

        public bool Accept(ActionConstraintContext context)
        {
            return string.Equals(
                context.RouteContext.HttpContext.Request.Query["version"],
                version,
                StringComparison.Ordinal
            );
        }
    }
}
