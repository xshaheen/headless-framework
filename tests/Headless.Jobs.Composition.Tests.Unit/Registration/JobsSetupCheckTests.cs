// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using GeneratedFixture = Headless.Jobs.GeneratedDiscoveryFixture;
using MiddlewareFixture = Headless.Jobs.DiscoveryFixture;

namespace Tests.Registration;

/// <summary>
/// A project's jobs reach a host through its generated module, and a host that adds one and never sets Jobs up stops at
/// its start instead of silently running nothing.
/// </summary>
public sealed class JobsSetupCheckTests : TestBase
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_register_the_jobs_of_a_module_added_on_either_side_of_the_jobs_setup(bool moduleFirst)
    {
        // given
        var builder = _WorkerBuilder();

        if (moduleFirst)
        {
            builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();
        }

        builder.Services.AddHeadlessJobs(jobs => jobs.DisableBackgroundServices());

        if (!moduleFirst)
        {
            builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();
        }

        // when
        using var host = builder.Build();
        await host.StartAsync(AbortToken);

        // then
        host.Services.GetRequiredService<JobFunctionRegistry>()
            .Functions.Keys.Should()
            .BeEquivalentTo(
                GeneratedFixture.DiscoveryJobs.FunctionName,
                GeneratedFixture.DiscoveryCloseDay.FunctionName
            );
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public void should_register_the_jobs_of_a_module_once_when_it_is_added_twice()
    {
        // given
        var services = new ServiceCollection();

        // when
        services.AddModule<GeneratedFixture.DiscoveryModule>();
        services.AddModule<GeneratedFixture.DiscoveryModule>();

        // then
        services.Where(x => x.ServiceType == typeof(JobsModuleContribution)).Should().ContainSingle();
        services.Where(x => x.ServiceType == typeof(IValidateOptions<JobsSetupRequirement>)).Should().ContainSingle();
    }

    [Fact]
    public async Task should_fail_the_start_of_a_worker_naming_each_module_and_the_call_to_add()
    {
        // given
        var builder = _WorkerBuilder();
        builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();
        builder.Services.AddModule<MiddlewareFixture.MiddlewareModule>();
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var failures = (await start.Should().ThrowAsync<OptionsValidationException>()).Which.Failures;
        failures
            .Should()
            .ContainSingle("one missing call is one failure, however many modules need it")
            .Which.Should()
            .Contain("Headless.Jobs.GeneratedDiscoveryFixture.DiscoveryModule")
            .And.Contain("Headless.Jobs.DiscoveryFixture.MiddlewareModule")
            .And.Contain("services.AddHeadlessJobs(...)");
    }

    [Fact]
    public async Task should_fail_the_start_of_a_web_host_and_of_a_test_server()
    {
        // given
        var builder = WebApplication.CreateSlimBuilder(
            new WebApplicationOptions { EnvironmentName = Headless.EnvironmentNames.Test }
        );
        builder.WebHost.UseTestServer();
        builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();
        await using var app = builder.Build();

        // when
        var start = () => app.StartAsync(AbortToken);

        // then
        await start.Should().ThrowAsync<OptionsValidationException>().WithMessage("*services.AddHeadlessJobs(...)*");
    }

    [Theory]
    [InlineData("check")]
    [InlineData("deploy")]
    public async Task should_fail_a_deploy_command_that_adds_the_module_and_not_the_jobs_setup(string command)
    {
        // given
        var builder = _WorkerBuilder();
        builder.Services.AddModule<GeneratedFixture.DiscoveryModule>();

        // when
        var exitCode = await builder.Build().RunHeadlessAsync([command], AbortToken);

        // then
        exitCode.Should().Be(1);
    }

    [Fact]
    public async Task should_fail_the_start_naming_the_tuned_job_when_a_host_only_tunes()
    {
        // given
        var builder = _WorkerBuilder();
        builder.Services.ConfigureJobs(jobs => jobs.Tune("billing.close-day", job => job.Concurrency(1)));
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start
            .Should()
            .ThrowAsync<OptionsValidationException>()
            .WithMessage("*'billing.close-day'*services.AddHeadlessJobs(...)*");
    }

    [Fact]
    public async Task should_start_a_host_whose_contribution_records_nothing()
    {
        // given a module that contributes only when a feature is on, in a host where it is off
        var builder = _WorkerBuilder();
        builder.Services.ConfigureJobs(static _ => { });
        using var host = builder.Build();

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start.Should().NotThrowAsync();
        await host.StopAsync(AbortToken);
    }

    private static HostApplicationBuilder _WorkerBuilder() =>
        Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { EnvironmentName = Headless.EnvironmentNames.Test }
        );
}
