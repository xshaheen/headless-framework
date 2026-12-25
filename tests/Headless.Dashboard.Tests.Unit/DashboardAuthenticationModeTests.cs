// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// A dashboard a host writes must choose its authentication mode: a host that chose none, or a value that is no mode,
/// does not start, so a forgotten or misspelled setting never publishes the dashboard.
/// </summary>
public sealed class DashboardAuthenticationModeTests : TestBase
{
    private const string _Name = "Reports";
    private const string _Section = "Headless:Dashboard:Authentication:Reports";

    public static TheoryData<string> Overloads => ["section", "configuration", "action", "action-with-services"];

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_not_start_when_the_host_sets_no_mode(string overload)
    {
        var act = () => _StartAsync(overload, new Dictionary<string, string?>(StringComparer.Ordinal), static _ => { });

        await _ShouldNameTheModesAsync(act);
    }

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_not_start_when_the_host_sets_credentials_without_a_mode(string overload)
    {
        var credentials = "admin:pass".ToBase64();

        var act = () =>
            _StartAsync(
                overload,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    [$"{_Section}:BasicCredentials"] = credentials,
                },
                auth => auth.BasicCredentials = credentials
            );

        await _ShouldNameTheModesAsync(act);
    }

    [Theory]
    [MemberData(nameof(Overloads))]
    public async Task should_not_start_when_the_mode_is_a_number_no_mode_has(string overload)
    {
        var act = () =>
            _StartAsync(
                overload,
                new Dictionary<string, string?>(StringComparer.Ordinal) { [$"{_Section}:Mode"] = "99" },
                static auth => auth.Mode = (DashboardAuthenticationMode)99
            );

        await _ShouldNameTheModesAsync(act);
    }

    [Theory]
    [InlineData("section")]
    [InlineData("configuration")]
    public async Task should_not_start_when_the_authentication_section_is_misspelled(string overload)
    {
        var act = () =>
            _StartAsync(
                overload,
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Authentication:Report:Mode"] = "Basic",
                    ["Headless:Dashboard:Authentication:Report:BasicCredentials"] = "admin:pass".ToBase64(),
                },
                static _ => { }
            );

        await _ShouldNameTheModesAsync(act);
    }

    [Theory]
    [InlineData("section")]
    [InlineData("configuration")]
    public async Task should_not_start_when_the_configured_mode_is_empty(string overload)
    {
        var act = () =>
            _StartAsync(
                overload,
                new Dictionary<string, string?>(StringComparer.Ordinal) { [$"{_Section}:Mode"] = "" },
                static _ => { }
            );

        await _ShouldNameTheModesAsync(act);
    }

    [Theory]
    [InlineData("section")]
    [InlineData("configuration")]
    public async Task should_not_start_when_the_configured_name_is_no_mode(string overload)
    {
        var act = () =>
            _StartAsync(
                overload,
                new Dictionary<string, string?>(StringComparer.Ordinal) { [$"{_Section}:Mode"] = "None" },
                static _ => { }
            );

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage($"*{_Section}:Mode*");
    }

    private static async Task _ShouldNameTheModesAsync(Func<Task> start)
    {
        var failures = (await start.Should().ThrowAsync<OptionsValidationException>()).Which.Failures;

        failures
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("Mode")
            .And.Contain("Anonymous")
            .And.Contain("Basic")
            .And.Contain("ApiKey")
            .And.Contain("Host")
            .And.Contain("WithNoAuth()");
    }

    private async Task _StartAsync(
        string overload,
        IReadOnlyDictionary<string, string?> settings,
        Action<DashboardAuthenticationOptions> configure
    )
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Configuration.AddInMemoryCollection(settings);

        _ = overload switch
        {
            "section" => builder.Services.AddDashboardAuthentication(_Name),
            "configuration" => builder.Services.AddDashboardAuthentication(
                _Name,
                builder.Configuration.GetSection(_Section)
            ),
            "action" => builder.Services.AddDashboardAuthentication(_Name, configure),
            "action-with-services" => builder.Services.AddDashboardAuthentication(_Name, (auth, _) => configure(auth)),
            _ => throw new ArgumentOutOfRangeException(nameof(overload), overload, message: null),
        };

        await using var app = builder.Build();
        app.MapGet("/reports/api/runs", () => "runs").RequireDashboardAuthentication(_Name);

        await app.StartAsync(AbortToken);
    }
}
