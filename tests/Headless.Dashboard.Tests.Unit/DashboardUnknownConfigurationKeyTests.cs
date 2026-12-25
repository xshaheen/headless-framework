// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>A dashboard host refuses a misspelled key in the sections it binds by hand or per instance.</summary>
public sealed class DashboardUnknownConfigurationKeyTests : TestBase
{
    [Theory]
    [InlineData("Headless:Dashboard:Forwarding:ForwardedAcces", "Operate", "ForwardedAccess")]
    [InlineData("Headless:Dashboard:Contributions:Disabel:0", "messaging.nav.gateway", "Disable")]
    [InlineData("Headless:Dashboard:Authentication:ops:ApiKeyy", "ops-api-key", "ApiKey")]
    public async Task should_stop_startup_when_a_dashboard_key_is_misspelled(string key, string value, string expected)
    {
        // given
        await using var provider = _BuildProvider([(key, value)]);

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        var exception = (await act.Should().ThrowAsync<Exception>()).Which;
        exception.ToString().Should().Contain($"Did you mean \"{expected}\"?").And.NotContain(value);
    }

    [Theory]
    // Only code sets the dashboard's own settings.
    [InlineData("Headless:Dashboard:BasePath", "Headless:Dashboard has no section \"BasePath\"")]
    // The dashboard computes it from the forwarding key and policy.
    [InlineData("Headless:Dashboard:Forwarding:IsEnabled", "Headless:Dashboard:Forwarding has no option \"IsEnabled\"")]
    public async Task should_stop_startup_when_no_binding_reads_the_dashboard_key(string key, string expected)
    {
        // given
        await using var provider = _BuildProvider([(key, "true")]);

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage($"{expected}*");
    }

    [Fact]
    public async Task should_name_the_forwarding_key_in_a_validation_error()
    {
        // given
        await using var provider = _BuildProvider([("Headless:Dashboard:Forwarding:Key", "short")]);

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage(
            "*'Headless:Dashboard:Forwarding:Key'*"
        );
    }

    [Fact]
    public async Task should_not_name_a_key_for_a_setting_that_only_code_sets()
    {
        // given
        await using var provider = _BuildProvider([], dashboard => dashboard.SetBasePath("/"));

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then: a key under the section would stop the next start
        var exception = (await act.Should().ThrowAsync<OptionsValidationException>()).Which;
        exception.Message.Should().Contain("BasePath cannot be the root path").And.NotContain("Headless:Dashboard");
    }

    [Fact]
    public async Task should_start_when_every_dashboard_key_is_valid()
    {
        // given
        await using var provider = _BuildProvider([
            ("Headless:Dashboard:Forwarding:Policy", "PeerPolicy"),
            ("Headless:Dashboard:Forwarding:ForwardedAccess", "Operate"),
            ("Headless:Dashboard:Contributions:Disable:0", "messaging.nav.gateway"),
            ("Headless:Dashboard:Contributions:Order:0:0", "messaging.nav.gateway"),
        ]);

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        await act.Should().NotThrowAsync();
    }

    private static ServiceProvider _BuildProvider(
        (string Key, string Value)[] values,
        Action<HeadlessDashboardSetupBuilder>? configure = null
    )
    {
        (string Key, string Value)[] authentication =
        [
            ("Headless:Dashboard:Authentication:ops:Mode", "ApiKey"),
            ("Headless:Dashboard:Authentication:ops:ApiKey", "a-valid-key"),
        ];

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                authentication.Concat(values).Select(value => KeyValuePair.Create(value.Key, (string?)value.Value))
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth().ConfigureForwarding().Contributions();
            configure?.Invoke(dashboard);
        });
        services.AddDashboardAuthentication("ops");

        return services.BuildServiceProvider();
    }
}
