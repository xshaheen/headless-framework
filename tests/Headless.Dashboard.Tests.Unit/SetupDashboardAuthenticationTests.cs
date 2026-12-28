// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class SetupDashboardAuthenticationTests : TestBase
{
    private const string _Name = "dashboard-a";
    private const string _OtherName = "dashboard-b";

    [Fact]
    public void add_dashboard_authentication_registers_a_keyed_auth_service_for_the_named_config()
    {
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddDashboardAuthentication(_Name, cfg =>
        {
            cfg.Mode = DashboardAuthenticationMode.ApiKey;
            cfg.ApiKey = "secret";
        });

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        var authService = scope.ServiceProvider.GetRequiredKeyedService<IAuthService>(_Name);
        authService.Should().BeOfType<AuthService>();
        authService.GetAuthInfo().Mode.Should().Be(DashboardAuthenticationMode.ApiKey);
        scope.ServiceProvider.GetService<IAuthService>().Should().BeNull();
    }

    [Fact]
    public async Task two_named_registrations_keep_independent_modes_and_credentials()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDashboardAuthentication(_Name, cfg => cfg.Mode = DashboardAuthenticationMode.Anonymous);
        services.AddDashboardAuthentication(_OtherName, cfg =>
        {
            cfg.Mode = DashboardAuthenticationMode.Basic;
            cfg.BasicCredentials = "admin:pass".ToBase64();
        });

        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var first = scope.ServiceProvider.GetRequiredKeyedService<IAuthService>(_Name);
        var second = scope.ServiceProvider.GetRequiredKeyedService<IAuthService>(_OtherName);

        first.GetAuthInfo().Mode.Should().Be(DashboardAuthenticationMode.Anonymous);
        second.GetAuthInfo().Mode.Should().Be(DashboardAuthenticationMode.Basic);
        (await first.AuthenticateAsync(new DefaultHttpContext(), AbortToken)).IsAuthenticated.Should().BeTrue();
        (await second.AuthenticateAsync(new DefaultHttpContext(), AbortToken)).IsAuthenticated.Should().BeFalse();
    }

    [Fact]
    public void add_dashboard_authentication_keeps_a_keyed_auth_service_registered_first()
    {
        var replacement = Substitute.For<IAuthService>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKeyedSingleton(_Name, replacement);

        services.AddDashboardAuthentication(_Name, cfg => cfg.Mode = DashboardAuthenticationMode.Anonymous);

        using var provider = services.BuildServiceProvider();
        provider.GetRequiredKeyedService<IAuthService>(_Name).Should().BeSameAs(replacement);
    }

    [Fact]
    public void add_dashboard_authentication_binds_the_named_config_from_configuration()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal) { ["Mode"] = "ApiKey", ["ApiKey"] = "secret" }
            )
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddDashboardAuthentication(_Name, configuration);

        using var provider = services.BuildServiceProvider();
        var config = provider.GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>().Get(_Name);
        config.Mode.Should().Be(DashboardAuthenticationMode.ApiKey);
        config.ApiKey.Should().Be("secret");
        provider
            .GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(_OtherName)
            .Mode.Should()
            .BeNull();
    }

    [Fact]
    public void add_dashboard_authentication_configures_the_named_config_with_the_service_provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(new ApiKeySource("from-services"));

        services.AddDashboardAuthentication(_Name, (cfg, sp) =>
        {
            cfg.Mode = DashboardAuthenticationMode.ApiKey;
            cfg.ApiKey = sp.GetRequiredService<ApiKeySource>().Key;
        });

        using var provider = services.BuildServiceProvider();
        provider
            .GetRequiredService<IOptionsMonitor<DashboardAuthenticationOptions>>()
            .Get(_Name)
            .ApiKey.Should()
            .Be("from-services");
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public void add_dashboard_authentication_rejects_a_blank_name(string name)
    {
        var services = new ServiceCollection();

        var act = () => services.AddDashboardAuthentication(name, _ => { });

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void add_dashboard_authentication_throws_for_basic_mode_without_credentials()
    {
        var act = () => _ResolveConfig(cfg => cfg.Mode = DashboardAuthenticationMode.Basic);

        act.Should().Throw<OptionsValidationException>().WithMessage("*BasicCredentials*");
    }

    [Theory]
    [InlineData("admin:pass")]
    [InlineData("not-valid-base64!!!")]
    [InlineData("bm9jb2xvbg==")] // "nocolon"
    [InlineData("OnBhc3M=")] // ":pass"
    public void add_dashboard_authentication_throws_for_basic_mode_with_malformed_credentials(string credentials)
    {
        var act = () =>
            _ResolveConfig(cfg =>
            {
                cfg.Mode = DashboardAuthenticationMode.Basic;
                cfg.BasicCredentials = credentials;
            });

        act.Should().Throw<OptionsValidationException>().WithMessage("*BasicCredentials*");
    }

    [Fact]
    public void add_dashboard_authentication_throws_for_api_key_mode_without_key()
    {
        var act = () => _ResolveConfig(cfg => cfg.Mode = DashboardAuthenticationMode.ApiKey);

        act.Should().Throw<OptionsValidationException>().WithMessage("*ApiKey*");
    }

    [Fact]
    public async Task add_dashboard_authentication_fails_startup_for_a_configured_custom_mode()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>(StringComparer.Ordinal) { ["Mode"] = "Custom" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDashboardAuthentication(_Name, configuration);

        await using var provider = services.BuildServiceProvider();
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*Mode*");
    }

    [Theory]
    [InlineData(DashboardAuthenticationMode.Anonymous)]
    [InlineData(DashboardAuthenticationMode.Host)]
    public void add_dashboard_authentication_passes_for_credentialless_modes(DashboardAuthenticationMode mode)
    {
        var act = () => _ResolveConfig(cfg => cfg.Mode = mode);

        act.Should().NotThrow();
    }

    [Fact]
    public void add_dashboard_authentication_passes_for_basic_with_credentials()
    {
        var act = () =>
            _ResolveConfig(cfg =>
            {
                cfg.Mode = DashboardAuthenticationMode.Basic;
                cfg.BasicCredentials = Convert.ToBase64String(Encoding.UTF8.GetBytes("admin:pass"));
            });

        act.Should().NotThrow();
    }

    public static TheoryData<string, Action<DashboardHostAuthenticationOptions>> InvalidHostOptions =>
        new()
        {
            {
                "SessionIdleTimeout",
                host =>
                {
                    host.SessionIdleTimeout = TimeSpan.FromHours(9);
                    host.SessionLifetime = TimeSpan.FromHours(8);
                }
            },
            { "SessionIdleTimeout", host => host.SessionIdleTimeout = TimeSpan.Zero },
            { "SessionLifetime", host => host.SessionLifetime = TimeSpan.FromMinutes(-1) },
            { "SessionLifetime", host => host.SessionLifetime = TimeSpan.MaxValue },
            {
                "SessionIdleTimeout",
                host =>
                {
                    host.SessionIdleTimeout = TimeSpan.MaxValue;
                    host.SessionLifetime = TimeSpan.MaxValue;
                }
            },
            { "RevalidationInterval", host => host.Revalidate = (_, _) => ValueTask.FromResult(true) },
            { "RevalidationInterval", host => host.RevalidationInterval = TimeSpan.Zero },
            { "SessionCookieName", host => host.SessionCookieName = "dashboard session" },
            { "SessionCookieName", host => host.SessionCookieName = "dashboard;path=/" },
            { "SessionCookieName", host => host.SessionCookieName = "dashboard\n" },
            { "SignInUrl", host => host.SignInUrl = "https://console.example/operations" },
            { "SignInUrl", host => host.SignInUrl = "//console.example/operations" },
            { "SignInUrl", host => host.SignInUrl = "/\\console.example/operations" },
            { "SignInUrl", host => host.SignInUrl = "console/operations" },
            { "SignInUrl", host => host.SignInUrl = "javascript:alert(1)" },
            { "SignInUrl", host => host.SignInUrl = "/console/operations#top" },
            {
                "SignInUrl",
                host =>
                {
                    host.SignInUrl = "/console/operations";
                    host.ChallengeScheme = "Idp";
                }
            },
        };

    [Theory]
#pragma warning disable xUnit1044 // The rows are option mutations; this theory does not need per-row enumeration in Test Explorer.
    [MemberData(nameof(InvalidHostOptions))]
#pragma warning restore xUnit1044
    public void add_dashboard_authentication_rejects_invalid_host_session_options(
        string property,
        Action<DashboardHostAuthenticationOptions> configure
    )
    {
        var act = () =>
            _ResolveConfig(cfg =>
            {
                cfg.Mode = DashboardAuthenticationMode.Host;
                configure(cfg.Host);
            });

        act.Should().Throw<OptionsValidationException>().WithMessage($"*{property}*");
    }

    [Fact]
    public void add_dashboard_authentication_accepts_valid_host_session_options()
    {
        var act = () =>
            _ResolveConfig(cfg =>
            {
                cfg.Mode = DashboardAuthenticationMode.Host;
                cfg.Host.SessionIdleTimeout = TimeSpan.FromMinutes(10);
                cfg.Host.SessionLifetime = TimeSpan.FromMinutes(10);
                cfg.Host.RevalidationInterval = TimeSpan.FromMinutes(5);
                cfg.Host.Revalidate = (_, _) => ValueTask.FromResult(true);
                cfg.Host.SessionCookieName = "__Host-ops-dashboard";
                cfg.Host.SignInUrl = "/console/operations?tab=jobs";
            });

        act.Should().NotThrow();
    }

    [Fact]
    public void add_dashboard_authentication_ignores_host_session_options_outside_host_mode()
    {
        var act = () =>
            _ResolveConfig(cfg =>
            {
                cfg.Mode = DashboardAuthenticationMode.Anonymous;
                cfg.Host.SessionIdleTimeout = TimeSpan.Zero;
            });

        act.Should().NotThrow();
    }

    private static void _ResolveConfig(Action<DashboardAuthenticationOptions> setupAction)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDashboardAuthentication(_Name, setupAction);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();

        // Resolving the keyed auth service reads the named DashboardAuthenticationOptions, which runs the
        // FluentValidation options pipeline: the single validation point for every construction path.
        scope.ServiceProvider.GetRequiredKeyedService<IAuthService>(_Name);
    }

    private sealed record ApiKeySource(string Key);
}
