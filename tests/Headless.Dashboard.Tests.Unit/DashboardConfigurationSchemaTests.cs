// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless.Dashboard;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NJsonSchema;

namespace Tests;

public sealed class DashboardConfigurationSchemaTests
{
    private static readonly string _RepoRoot = _FindRepoRoot();

    [Fact]
    public async Task should_validate_dashboard_schema_contents_defaults_exclusions_and_payloads()
    {
        DashboardForwardingOptions.SectionPath.Should().Be("Headless:Dashboard:Forwarding");
        AuthConfig.SectionPath.Should().Be("Headless:Dashboard:Authentication");
        ContributionOverrides.SectionPath.Should().Be("Headless:Dashboard:Contributions");

        var schemaPath = Path.Combine(_RepoRoot, "src", "Headless.Dashboard", "ConfigurationSchema.json");
        File.Exists(schemaPath).Should().BeTrue();

        var schemaJson = await File.ReadAllTextAsync(schemaPath, TestContext.Current.CancellationToken);
        using var doc = JsonDocument.Parse(schemaJson);

        var dashProps = doc
            .RootElement.GetProperty("properties")
            .GetProperty("Headless")
            .GetProperty("properties")
            .GetProperty("Dashboard")
            .GetProperty("properties");

        var fwdProps = dashProps.GetProperty("Forwarding").GetProperty("properties");
        fwdProps.GetProperty("MaxClockSkew").GetProperty("default").GetString().Should().Be("00:01:00");
        fwdProps.GetProperty("MaxResponseBytes").GetProperty("default").GetInt32().Should().Be(4 * 1024 * 1024);
        fwdProps.GetProperty("ForwardedAccess").GetProperty("default").GetString().Should().Be("View");
        fwdProps.TryGetProperty("IsEnabled", out _).Should().BeFalse();

        var authProps = dashProps.GetProperty("Authentication").GetProperty("properties");
        authProps.GetProperty("Mode").TryGetProperty("default", out _).Should().BeFalse();
        authProps.TryGetProperty("IsEnabled", out _).Should().BeFalse();
        authProps.TryGetProperty("SignInAvailable", out _).Should().BeFalse();
        authProps.GetProperty("Host").GetProperty("properties").TryGetProperty("Revalidate", out _).Should().BeFalse();

        var schema = await JsonSchema.FromJsonAsync(schemaJson, TestContext.Current.CancellationToken);

        schema
            .Validate(
                """
                {
                  "Headless": {
                    "Dashboard": {
                      "Forwarding": {
                        "Policy": "InternalNodes",
                        "AllowInsecurePeers": false,
                        "ForwardedAccess": "Operate",
                        "MaxClockSkew": "00:02:00"
                      },
                      "Authentication": {
                        "Mode": "ApiKey",
                        "ApiKey": "secret-key",
                        "ops": {
                          "Mode": "Host",
                          "Host": {
                            "ViewPolicy": "OpsView",
                            "OperatePolicy": "OpsOperate"
                          }
                        }
                      }
                    }
                  }
                }
                """
            )
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Forwarding": { "ForwardedAccess": "Admin" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Forwarding": { "Policyy": "Internal" } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Authentication": { "ops": { "Mode": "Anonymous" } } } } }""")
            .Should()
            .BeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Authentication": { "ops": { "Mode": "None" } } } } }""")
            .Should()
            .NotBeEmpty();

        schema
            .Validate("""{ "Headless": { "Dashboard": { "Authentication": { "ops": { "ApiKeyy": "x" } } } } }""")
            .Should()
            .NotBeEmpty();
    }

    [Fact]
    public void should_bind_forwarding_contributions_and_authentication_from_canonical_sections_and_preserve_order()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Forwarding:Policy"] = "PeerPolicy",
                    ["Headless:Dashboard:Forwarding:ForwardedAccess"] = "Operate",
                    ["Headless:Dashboard:Contributions:Disable:0"] = "messaging.nav.gateway",
                    ["Headless:Dashboard:Authentication:ops:Mode"] = "ApiKey",
                    ["Headless:Dashboard:Authentication:ops:ApiKey"] = "ops-api-key",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddHeadlessDashboard(dashboard =>
            dashboard
                .WithNoAuth()
                .ConfigureForwarding(f => f.Policy = "BeforePolicy")
                .ConfigureForwarding()
                .Contributions()
                .Contributions(c => c.Disable("jobs.nav.runs"))
        );
        services.AddDashboardAuthentication("ops");

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;

        // Call-order precedence: ConfigureForwarding() after delegate overrides Policy.
        options.Forwarding.Policy.Should().Be("PeerPolicy");
        options.Forwarding.ForwardedAccess.Should().Be(DashboardForwardedAccess.Operate);
        options.Contributions.DisabledIds.Should().ContainInOrder("messaging.nav.gateway", "jobs.nav.runs");

        var auth = provider.GetRequiredService<IOptionsMonitor<AuthConfig>>().Get("ops");
        auth.Mode.Should().Be(AuthMode.ApiKey);
        auth.ApiKey.Should().Be("ops-api-key");

        // Invalid named auth reports canonical key.
        var invalidConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Authentication:broken:Mode"] = "ApiKey",
                }
            )
            .Build();

        var invalidServices = new ServiceCollection();
        invalidServices.AddSingleton<IConfiguration>(invalidConfig);
        invalidServices.AddDashboardAuthentication("broken");

        using (var invalidProvider = invalidServices.BuildServiceProvider())
        {
            var act = () => invalidProvider.GetRequiredService<IOptionsMonitor<AuthConfig>>().Get("broken");
            act.Should()
                .Throw<OptionsValidationException>()
                .WithMessage("*Headless:Dashboard:Authentication:broken:ApiKey*");
        }

        // Invalid forwarding key reports canonical key.
        var invalidForwardingConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:Dashboard:Forwarding:Key"] = "too-short",
                }
            )
            .Build();

        var invalidForwardingServices = new ServiceCollection();
        invalidForwardingServices.AddSingleton<IConfiguration>(invalidForwardingConfig);
        invalidForwardingServices.AddHeadlessDashboard(d => d.WithNoAuth().ConfigureForwarding());

        using var invalidForwardingProvider = invalidForwardingServices.BuildServiceProvider();
        var forwardingAct = () =>
            invalidForwardingProvider.GetRequiredService<IOptions<HeadlessDashboardOptions>>().Value;
        forwardingAct.Should().Throw<OptionsValidationException>().WithMessage("*Headless:Dashboard:Forwarding:Key*");
    }

    private static string _FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "headless-framework.slnx")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException($"Could not locate repository root above '{AppContext.BaseDirectory}'.");
    }
}
