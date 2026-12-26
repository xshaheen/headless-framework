// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Hosting;

namespace Tests.DevelopmentOnly;

[Collection(HostConsoleCollection.Name)]
public sealed class DevelopmentOnlyRuleVerbTests : TestBase
{
    [Fact]
    public async Task should_fail_describe_naming_the_rule_when_a_staging_host_runs_deploy_steps_on_start()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Staging;
                builder.Services.AddDeployStepsOnStartup();
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        (run.StandardOutput + run.StandardError)
            .Should()
            .Contain("Headless development-only check failed")
            .And.Contain("Hosting.DeployStepsOnStartup");
    }

    [Fact]
    public async Task should_fail_check_naming_the_rule_when_a_staging_host_runs_deploy_steps_on_start()
    {
        // when
        var run = await HostConsoleRun.CheckAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Staging;
                builder.Services.AddDeployStepsOnStartup();
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        (run.StandardOutput + run.StandardError).Should().Contain("Hosting.DeployStepsOnStartup");
    }

    [Fact]
    public async Task should_pass_describe_when_the_staging_host_allows_the_rule()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Staging;
                builder.Services.AddDeployStepsOnStartup();
                builder.Services.ConfigureDevelopmentOnlyRules(options =>
                    options.AllowOutsideDevelopment(DevelopmentOnlyRules.DeployStepsOnStartup)
                );
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        run.StandardError.Should().NotContain("development-only");
    }
}
