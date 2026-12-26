// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>The dashboard binds these sections itself, so each call has to report its section to the startup check.</summary>
public sealed class DashboardUnknownConfigurationKeyTests : TestBase
{
    [Theory]
    [InlineData("Forwarding", "ForwardedAcces", true)]
    [InlineData("Forwarding", "ForwardedAcces", false)]
    [InlineData("Contributions", "Disabel", true)]
    [InlineData("Contributions", "Disabel", false)]
    public async Task should_stop_the_start_when_a_dashboard_key_is_misspelled(
        string section,
        string key,
        bool passSection
    )
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([KeyValuePair.Create($"Headless:Dashboard:{section}:{key}", (string?)"value")])
            .Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessDashboard(dashboard =>
        {
            dashboard.WithNoAuth();

            if (passSection)
            {
                dashboard
                    .ConfigureForwarding(configuration.GetSection(DashboardForwardingOptions.SectionPath))
                    .Contributions(configuration.GetSection(ContributionOverrides.SectionPath));
            }
            else
            {
                dashboard.ConfigureForwarding().Contributions();
            }
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>()).WithMessage(
            $"Headless:Dashboard:{section} has no option \"{key}\"*"
        );
    }
}
