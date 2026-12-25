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
using Tests.Streaming;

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
    public async Task should_report_and_open_nothing_when_an_open_dashboard_loses_its_mode(
        DashboardAuthenticationMode? mode
    )
    {
        var auth = new SwitchableAuth { Mode = DashboardAuthenticationMode.Anonymous };
        await using var app = await _StartShellAsync(auth);
        using var client = ShellTestHost.Client(app);
        (await ShellTestHost.InfoAsync(client, cookie: null, AbortToken))
            .GetProperty("authenticated")
            .GetBoolean()
            .Should()
            .BeTrue();

        auth.Mode = mode;

        var info = await ShellTestHost.InfoAsync(client, cookie: null, AbortToken);
        info.GetProperty("authenticated").GetBoolean().Should().BeFalse();
        info.GetProperty("canOperate").GetBoolean().Should().BeFalse();
        info.GetProperty("modules").GetProperty("diag").GetProperty("canView").GetBoolean().Should().BeFalse();
        using var signOut = await ShellTestHost.SendAsync(
            client,
            HttpMethod.Post,
            "/headless/api/auth/sign-out",
            AbortToken
        );
        signOut.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Theory]
    [MemberData(nameof(UndefinedModes))]
    public async Task should_close_a_live_stream_at_once(DashboardAuthenticationMode? mode)
    {
        var auth = new SwitchableAuth { Mode = DashboardAuthenticationMode.Anonymous };
        var time = ShellTestHost.NewTime();
        await using var app = await StreamTestHost.StartAsync(
            time,
            new FakeChangeStore(time),
            dashboard => dashboard.AddModule<DiagStreamModule, DiagStreamModuleOptions>("diag"),
            services => services.AddSingleton<IOptionsMonitor<DashboardAuthenticationOptions>>(auth),
            AbortToken
        );
        using var client = app.GetTestClient();
        await using var open = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag"), AbortToken);
        (await open.NextAsync(AbortToken)).Should().NotBeNull();

        auth.Mode = mode;

        await using var stream = await SseStream.OpenAsync(client, StreamTestHost.StreamPath("diag"), AbortToken);
        (await stream.NextAsync(AbortToken)).Should().BeNull();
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

    private Task<WebApplication> _StartShellAsync(SwitchableAuth auth, Action<IServiceCollection>? configure = null)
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
