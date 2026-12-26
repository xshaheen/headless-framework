// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Security.Claims;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tests.Authentication;
using Tests.Modules.Fixtures;
using Tests.Serving.Fixtures;

namespace Tests;

/// <summary>
/// Options validation refuses an unset or undefined mode, but access never depends on it: with the options pipeline
/// replaced, every reader of the mode still admits only under the modes it names.
/// </summary>
public sealed class DashboardUndefinedModeTests : TestBase
{
    private const string _Name = "Reports";

    public static TheoryData<DashboardAuthenticationMode?> UndefinedModes =>
        [(DashboardAuthenticationMode?)null, (DashboardAuthenticationMode)99];

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_refuse_to_build_a_protected_endpoint(DashboardAuthenticationMode? mode)
    {
        var act = () => _StartHostWrittenAsync(mode, static endpoint => endpoint.RequireDashboardAuthentication(_Name));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'Reports'*Mode must be set*");
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_refuse_to_build_an_operator_endpoint(DashboardAuthenticationMode? mode)
    {
        var act = () => _StartHostWrittenAsync(mode, static endpoint => endpoint.RequireDashboardOperation(_Name));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*'Reports'*Mode must be set*");
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_refuse_to_build_the_shell_endpoints(DashboardAuthenticationMode? mode)
    {
        var act = () => _StartShellAsync(new SwitchableAuth { Mode = mode });

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Mode must be set*");
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_deny_a_signed_in_user_every_permission(DashboardAuthenticationMode? mode)
    {
        // Accepts every request, as a host's own service may, so only the mode check can refuse.
        var acceptAll = Substitute.For<IAuthService>();
        acceptAll
            .AuthenticateAsync(Arg.Any<HttpContext>(), Arg.Any<CancellationToken>())
            .Returns(AuthResult.Success("ops"));
        var auth = new SwitchableAuth { Mode = DashboardAuthenticationMode.Basic };
        await using var app = await _StartShellAsync(auth, services =>
            services.AddKeyedSingleton(SetupDashboard.AuthenticationName, acceptAll)
        );
        var permissions = app.Services.GetRequiredService<DashboardPermissions>();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "ops")], "test"));
        var context = new DefaultHttpContext { RequestServices = app.Services, User = user };

        (await _GrantsAsync(permissions, context)).Should().AllBeEquivalentTo(true);

        auth.Mode = mode;

        (await _GrantsAsync(permissions, context)).Should().AllBeEquivalentTo(false);
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_answer_no_request_until_an_open_dashboard_has_its_mode_back(
        DashboardAuthenticationMode? mode
    )
    {
        var auth = new SwitchableAuth { Mode = DashboardAuthenticationMode.Anonymous };
        using var hostEndpoints = new ChangingEndpointDataSource();
        await using var app = await _StartShellAsync(auth, mapHost: host =>
            ((IEndpointRouteBuilder)host).DataSources.Add(hostEndpoints)
        );
        using var client = ShellTestHost.Client(app);
        (HttpMethod Method, string Path)[] endpoints =
        [
            (HttpMethod.Get, "/headless/"),
            (HttpMethod.Get, ShellTestHost.InfoPath),
            (HttpMethod.Post, ShellTestHost.SessionPath),
            (HttpMethod.Post, "/headless/api/auth/sign-out"),
            (HttpMethod.Get, "/headless/api/diag/whoami"),
            (HttpMethod.Get, "/headless/api/stream?topics=diag"),
        ];

        auth.Mode = mode;
        // Routing builds every endpoint again, and a rule read from the changed mode would refuse to be built.
        hostEndpoints.RaiseChanged();

        foreach (var (method, path) in endpoints)
        {
            using var refused = await ShellTestHost.SendAsync(client, method, path, AbortToken);
            refused.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "of {0} {1}", method, path);
        }

        auth.Mode = DashboardAuthenticationMode.Anonymous;

        (await ShellTestHost.InfoAsync(client, cookie: null, AbortToken))
            .GetProperty("authenticated")
            .GetBoolean()
            .Should()
            .BeTrue();
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public void should_end_every_session(DashboardAuthenticationMode? mode)
    {
        var provider = new EphemeralDataProtectionProvider();
        var session = new ClaimsPrincipal(new ClaimsIdentity("test"));

        _IsCurrent(DashboardAuthenticationMode.Host).Should().BeTrue();
        _IsCurrent(mode).Should().BeFalse();

        bool _IsCurrent(DashboardAuthenticationMode? value) =>
            CredentialFingerprint.IsCurrent(
                provider,
                _Name,
                new DashboardAuthenticationOptions { Mode = value },
                session
            );
    }

    [Theory]
    [InlineData(DashboardAuthenticationMode.Basic)]
    [InlineData(DashboardAuthenticationMode.ApiKey)]
    public void should_match_no_session_when_a_credential_mode_has_no_credential(DashboardAuthenticationMode mode)
    {
        var session = new ClaimsPrincipal(new ClaimsIdentity("test"));

        CredentialFingerprint
            .IsCurrent(
                new EphemeralDataProtectionProvider(),
                _Name,
                new DashboardAuthenticationOptions { Mode = mode },
                session
            )
            .Should()
            .BeFalse();
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_refuse_forwarding(DashboardAuthenticationMode? mode)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Services.AddSingleton<IOptionsMonitor<DashboardAuthenticationOptions>>(
            new SwitchableAuth { Mode = mode }
        );
        builder.Services.AddHeadlessDashboard(dashboard =>
            dashboard.WithBasicAuth("ops", "secret").ConfigureForwarding(options => options.Key = new string('k', 32))
        );
        await using var app = builder.Build();
        var validator = app
            .Services.GetServices<IHeadlessStartupValidator>()
            .OfType<ForwardingStartupValidator>()
            .Single();

        var act = () => validator.ValidateAsync(AbortToken);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            "*forwarding cannot run*Configure dashboard authentication*"
        );
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_not_serve_a_page_that_names_a_mode(DashboardAuthenticationMode? mode)
    {
        await using var app = await ServingHost.StartAsync(
            dashboard => dashboard.Services.PostConfigure<HeadlessDashboardOptions>(options => options.AuthMode = mode),
            session: null,
            beforeRouting: null,
            AbortToken
        );
        using var client = app.GetTestClient();

        var act = () => client.GetStringAsync("/headless/", AbortToken);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*Mode must be set*");
    }

    private static async Task<bool[]> _GrantsAsync(DashboardPermissions permissions, HttpContext context)
    {
        var access = await permissions.GetModuleAccessAsync(context, context.User, session: null);
        var snapshot = await permissions.GetSessionSnapshotAsync(context);

        return
        [
            access["diag"].CanView,
            access["diag"].CanOperate,
            access["diag"].CanReadPayload,
            snapshot.Authenticated,
            snapshot.CanOperate,
            snapshot.MayView("diag"),
            snapshot.MayReadPayload("diag"),
            await permissions.CanAccessAsync(context, context.User, session: null, "diag", operate: false),
            await permissions.CanAccessAsync(context, context.User, session: null, "diag", operate: true),
            await permissions.CanAccessAsync(context, context.User, session: null, moduleId: null, operate: false),
        ];
    }

    private Task<WebApplication> _StartShellAsync(
        SwitchableAuth auth,
        Action<IServiceCollection>? configure = null,
        Action<WebApplication>? mapHost = null
    )
    {
        return ShellTestHost.StartAsync(
            dashboard => dashboard.WithNoAuth().AddModule<DiagEndpointModule, DiagModuleOptions>("diag"),
            new ShellTestHostOptions
            {
                Time = ShellTestHost.NewTime(),
                ConfigureServices = services =>
                {
                    services.AddSingleton<IOptionsMonitor<DashboardAuthenticationOptions>>(auth);
                    configure?.Invoke(services);
                },
                MapHost = mapHost,
            },
            AbortToken
        );
    }

    private async Task _StartHostWrittenAsync(
        DashboardAuthenticationMode? mode,
        Action<IEndpointConventionBuilder> protect
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton<IOptionsMonitor<DashboardAuthenticationOptions>>(
            new SwitchableAuth { Mode = mode }
        );
        builder.Services.AddDashboardAuthentication(_Name, static auth =>
            auth.Mode = DashboardAuthenticationMode.Basic
        );

        await using var app = builder.Build();
        protect(app.MapGet("/reports/api/runs", () => "runs"));

        await app.StartAsync(AbortToken);
    }

    /// <summary>Stands in for the options pipeline, validation included, with a mode a test can change while a host runs.</summary>
    private sealed class SwitchableAuth : IOptionsMonitor<DashboardAuthenticationOptions>
    {
        public required DashboardAuthenticationMode? Mode { get; set; }

        public DashboardAuthenticationOptions CurrentValue => Get(name: null);

        public DashboardAuthenticationOptions Get(string? name) => new() { Mode = Mode };

        public IDisposable? OnChange(Action<DashboardAuthenticationOptions, string?> listener) => null;
    }
}
