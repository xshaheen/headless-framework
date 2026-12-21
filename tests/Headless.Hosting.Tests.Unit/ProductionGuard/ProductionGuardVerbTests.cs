// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Tests.Hosting;

namespace Tests.ProductionGuard;

[Collection(HostConsoleCollection.Name)]
public sealed class ProductionGuardVerbTests : TestBase
{
    [Fact]
    public async Task should_fail_describe_naming_the_rule_when_a_production_host_runs_deploy_steps_on_start()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production;
                builder.Services.AddDeployStepsOnStartup();
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        (run.StandardOutput + run.StandardError)
            .Should()
            .Contain("Headless production guard failed")
            .And.Contain("Hosting.DeployStepsOnStartup");
    }

    [Fact]
    public async Task should_fail_check_naming_the_rule_when_a_production_host_runs_deploy_steps_on_start()
    {
        // when
        var run = await HostConsoleRun.CheckAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production;
                builder.Services.AddDeployStepsOnStartup();
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(1);
        (run.StandardOutput + run.StandardError).Should().Contain("Hosting.DeployStepsOnStartup");
    }

    [Fact]
    public async Task should_pass_describe_when_the_production_host_acknowledges_the_rule()
    {
        // when
        var run = await HostConsoleRun.DescribeAsync(
            static builder =>
            {
                builder.Environment.EnvironmentName = Microsoft.Extensions.Hosting.Environments.Production;
                builder.Services.AddDeployStepsOnStartup();
                builder.Services.ConfigureProductionGuard(options =>
                    options.AllowInProduction(ProductionGuardRules.DeployStepsOnStartup)
                );
            },
            AbortToken
        );

        // then
        run.ExitCode.Should().Be(0);
        run.StandardError.Should().NotContain("production guard");
    }
}
