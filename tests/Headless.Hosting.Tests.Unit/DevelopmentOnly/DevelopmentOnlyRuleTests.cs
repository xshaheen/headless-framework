// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Provisioning;

namespace Tests.DevelopmentOnly;

public sealed class DevelopmentOnlyRuleTests : TestBase
{
    private const string _EmailsReason = "The emails sender writes files.";
    private const string _JobsReason = "Jobs keep their in-memory store.";

    [Fact]
    public async Task should_fail_the_start_naming_the_deploy_steps_rule_when_a_staging_host_runs_deploy_steps_on_start()
    {
        // given
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDeployStepsOnStartup();
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failure = await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal("Hosting.DeployStepsOnStartup");
        failure
            .Which.Message.Should()
            .Contain("resources provision")
            .And.Contain("options.AllowOutsideDevelopment(\"Hosting.DeployStepsOnStartup\")");
    }

    [Fact]
    public async Task should_fail_before_provisioning_or_seeding_when_a_staging_host_runs_deploy_steps_on_start()
    {
        // given
        List<string> log = [];
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddResourceProvisioner(_ => new RecordingProvisioner("Schema", "orders", log));
        builder.Services.AddSeeder(_ => new RecordingSeeder(log));
        builder.Services.AddDeployStepsOnStartup();
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        log.Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_before_seeding_when_a_staging_host_seeds_on_start_and_starts_services_concurrently()
    {
        // given a host whose startup validators run beside the seeding instead of before it
        List<string> log = [];
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.Configure<HostOptions>(options => options.ServicesStartConcurrently = true);
        builder.Services.AddSeeder(_ => new RecordingSeeder(log));
        builder.Services.AddDeployStepsOnStartup(options => options.Resources = ResourceStartupAction.None);
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        log.Should().BeEmpty();
    }

    [Fact]
    public async Task should_list_every_triggered_rule_in_one_failure_when_several_are_not_allowed()
    {
        // given
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.AddDevelopmentOnlyRule("Jobs.InMemoryPersistence", _JobsReason, static _ => true);
        builder.Services.AddDevelopmentOnlyRule("Fencing.InMemory", "Not triggered.", static _ => false);
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failure = await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal("Emails.Dev", "Jobs.InMemoryPersistence");
        failure
            .Which.Message.Should()
            .StartWith("Headless development-only check failed: 2 ")
            .And.Contain($"  - Emails.Dev: {_EmailsReason}")
            .And.Contain($"  - Jobs.InMemoryPersistence: {_JobsReason}")
            .And.NotContain("Fencing.InMemory");
    }

    [Fact]
    public async Task should_judge_a_conditional_rule_against_registrations_added_after_it_was_declared()
    {
        // given a rule declared before the registration it reads, as a feature declares it before the app replaces it
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDevelopmentOnlyRule("Jobs.InMemoryPersistence", _JobsReason, static services =>
            !services.Any(d => d.ServiceType == typeof(DurableMarker))
        );
        builder.Services.AddSingleton<DurableMarker>();
        using var host = builder.Build();

        // when
        await host.StartAsync(AbortToken);
        await host.StopAsync(AbortToken);

        // then: the start succeeded because the rule saw the later registration
        host.Services.GetService<DurableMarker>().Should().NotBeNull();
    }

    [Fact]
    public async Task should_start_when_every_triggered_rule_is_allowed_in_code()
    {
        // given
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.AddDevelopmentOnlyRule("Jobs.InMemoryPersistence", _JobsReason, static _ => true);
        builder.Services.ConfigureDevelopmentOnlyRules(options =>
            options.AllowOutsideDevelopment("Emails.Dev").AllowOutsideDevelopment("Jobs.InMemoryPersistence")
        );
        using var host = builder.Build();

        // when
        var act = async () =>
        {
            await host.StartAsync(AbortToken);
            await host.StopAsync(AbortToken);
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_start_when_the_rule_is_allowed_from_configuration()
    {
        // given
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Configuration.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Headless:DevelopmentOnly:AllowedRules:0"] = "Emails.Dev" }
        );
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.ConfigureDevelopmentOnlyRules(builder.Configuration.GetSection("Headless:DevelopmentOnly"));
        using var host = builder.Build();

        // when
        var act = async () =>
        {
            await host.StartAsync(AbortToken);
            await host.StopAsync(AbortToken);
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_still_fail_on_the_real_rule_when_the_allowed_id_matches_no_rule()
    {
        // given a typo in the allowed ID
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.ConfigureDevelopmentOnlyRules(options => options.AllowOutsideDevelopment("Email.Dev"));
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failure = await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal("Emails.Dev");
    }

    [Fact]
    public async Task should_report_a_rule_once_when_it_is_declared_twice()
    {
        // given
        var builder = _CreateBuilder(Microsoft.Extensions.Hosting.Environments.Staging);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failure = await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal("Emails.Dev");
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    [InlineData("development")]
    [InlineData("TEST")]
    public async Task should_start_with_triggered_rules_when_the_environment_is_development_or_test(string environment)
    {
        // given
        var builder = _CreateBuilder(environment);
        builder.Services.AddDeployStepsOnStartup();
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        using var host = builder.Build();

        // when
        var act = async () =>
        {
            await host.StartAsync(AbortToken);
            await host.StopAsync(AbortToken);
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    [InlineData("prod")]
    [InlineData("Testing")]
    public async Task should_fail_the_start_naming_every_rule_when_the_environment_is_not_development_or_test(
        string environment
    )
    {
        // given
        var builder = _CreateBuilder(environment);
        builder.Services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        builder.Services.AddDevelopmentOnlyRule("Jobs.InMemoryPersistence", _JobsReason);
        using var host = builder.Build();

        // when
        var act = () => host.StartAsync(AbortToken);

        // then
        var failure = await act.Should().ThrowAsync<DevelopmentOnlyRuleException>();
        failure.Which.RuleIds.Should().Equal("Emails.Dev", "Jobs.InMemoryPersistence");
        failure
            .Which.Message.Should()
            .Contain($"in the '{environment}' environment")
            .And.Contain("options.AllowOutsideDevelopment(\"Emails.Dev\")")
            .And.Contain("options.AllowOutsideDevelopment(\"Jobs.InMemoryPersistence\")");
    }

    [Fact]
    public async Task should_not_guard_a_container_without_a_host_environment()
    {
        // given
        var services = new ServiceCollection();
        services.AddDevelopmentOnlyRule("Emails.Dev", _EmailsReason);
        await using var provider = services.BuildServiceProvider();

        // when
        var act = async () =>
        {
            foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
            {
                await validator.ValidateAsync(AbortToken);
            }
        };

        // then
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public void should_reject_a_blank_rule_id()
    {
        // given
        var services = new ServiceCollection();

        // when
        var act = () => services.AddDevelopmentOnlyRule(" ", _EmailsReason);

        // then
        act.Should().Throw<ArgumentException>();
    }

    private static HostApplicationBuilder _CreateBuilder(string environment)
    {
        return Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { EnvironmentName = environment });
    }

    private sealed class DurableMarker;

    private sealed class RecordingSeeder(List<string> log) : ISeeder
    {
        public string Name => "Recording";

        public Task SeedAsync(CancellationToken cancellationToken)
        {
            log.Add("seed");

            return Task.CompletedTask;
        }
    }
}
