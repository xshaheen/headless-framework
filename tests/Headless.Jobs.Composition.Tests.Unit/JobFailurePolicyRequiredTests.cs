// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// A host refuses to start while one of its jobs has no failure policy. The job's declaration, <c>Tune</c>, and the host
/// default each give it one; configuration only adjusts a policy.
/// </summary>
public sealed class JobFailurePolicyRequiredTests : TestBase
{
    private const string _Alpha = "required.alpha";
    private const string _Beta = "required.beta";
    private const string _Stated = "required.stated";
    private const string _Broken = "required.broken";

    [Fact]
    public async Task should_name_every_job_without_a_policy_and_the_three_ways_to_state_one_when_the_host_starts()
    {
        // given
        using var host = _Host(options => options.AddModule<UndecidedJobsModule>());

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var message = (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message
            .Should()
            .Contain($"'{_Alpha}' in '{typeof(UndecidedJobsModule)}', '{_Beta}' in '{typeof(UndecidedJobsModule)}'.")
            .And.NotContain(_Stated)
            .And.Contain("FailurePolicy = typeof(TPolicy)")
            .And.Contain("Tune(")
            .And.Contain("DefaultFailurePolicy<TPolicy>()")
            .And.Contain(nameof(NoRetryFailurePolicy));
        message.Split("These jobs have no failure policy").Should().HaveCount(2, "one message covers every job");
    }

    [Theory]
    [InlineData(HostShape.EnqueueOnly)]
    [InlineData(HostShape.EnqueueOnlyWithoutInitialization)]
    [InlineData(HostShape.RunsOtherJobsOnly)]
    public async Task should_stop_the_start_of_a_host_that_does_not_run_the_undecided_job(HostShape shape)
    {
        // given
        using var host = _Host(options =>
        {
            options.AddModule<UndecidedJobsModule>();
            _ = shape switch
            {
                HostShape.EnqueueOnly => options.DisableBackgroundServices(),
                HostShape.EnqueueOnlyWithoutInitialization => options
                    .DisableBackgroundServices()
                    .DisableStartupInitialization(),
                _ => options.RunOnly(_Stated),
            };
        });

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*'{_Alpha}'*'{_Beta}'*");
    }

    [Theory]
    [InlineData(PolicySource.Declaration)]
    [InlineData(PolicySource.Tuning)]
    [InlineData(PolicySource.HostDefault)]
    public async Task should_start_when_one_source_states_the_no_retry_policy(PolicySource source)
    {
        // given
        using var host = _Host(options =>
        {
            options.DisableBackgroundServices();
            _ = source switch
            {
                PolicySource.Declaration => options.AddModule<StatedJobsModule>(),
                PolicySource.Tuning => options
                    .AddModule<UndecidedJobsModule>()
                    .Tune(_Alpha, job => job.FailurePolicy<NoRetryFailurePolicy>())
                    .Tune(_Beta, job => job.FailurePolicy<NoRetryFailurePolicy>()),
                _ => options.AddModule<UndecidedJobsModule>().DefaultFailurePolicy<NoRetryFailurePolicy>(),
            };
        });

        // when
        await host.StartAsync(AbortToken);

        // then
        var registry = host.Services.GetRequiredService<JobFunctionRegistry>();
        string[] identities = source is PolicySource.Declaration ? [_Stated] : [_Alpha, _Beta, _Stated];
        identities.Should().AllSatisfy(x => registry.GetFailurePolicy(x).TotalAttempts.Should().Be(1));
        await host.StopAsync(AbortToken);
    }

    [Fact]
    public async Task should_not_accept_a_configuration_override_as_a_policy()
    {
        // given
        using var host = _Host(
            options => options.AddModule<UndecidedJobsModule>().DisableBackgroundServices(),
            ($"Headless:Jobs:Jobs:{_Alpha}:FailurePolicy:ImmediateRetries", "3"),
            ($"Headless:Jobs:Jobs:{_Beta}:FailurePolicy:ImmediateRetries", "3")
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        await start
            .Should()
            .ThrowAsync<InvalidOperationException>()
            .WithMessage($"*'{_Alpha}'*'{_Beta}'*Headless:Jobs:Jobs configuration only adjusts a policy.*");
    }

    [Fact]
    public async Task should_report_only_the_missing_policy_when_configuration_adjusts_an_undecided_job()
    {
        // given
        using var host = _Host(
            options => options.AddModule<UndecidedJobsModule>().DisableBackgroundServices(),
            ($"Headless:Jobs:Jobs:{_Alpha}:FailurePolicy:DelayedRetries", "6"),
            ($"Headless:Jobs:Jobs:{_Alpha}:FailurePolicy:DelayedMaxDelay", "00:30:00"),
            ($"Headless:Jobs:Jobs:{_Beta}:FailurePolicy:DelayedInitialDelay", "00:01:00")
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var message = (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message
            .Should()
            .Contain($"These jobs have no failure policy: '{_Alpha}'")
            .And.NotContain("does not describe a valid failure policy");
    }

    [Fact]
    public async Task should_report_only_the_broken_declaration_when_configuration_adjusts_its_job()
    {
        // given
        using var host = _Host(
            options => options.AddModule<BrokenJobsModule>().DisableBackgroundServices(),
            ($"Headless:Jobs:Jobs:{_Broken}:FailurePolicy:DelayedRetries", "6"),
            ($"Headless:Jobs:Jobs:{_Broken}:FailurePolicy:DelayedMaxDelay", "00:30:00")
        );

        // when
        var start = () => host.StartAsync(AbortToken);

        // then
        var message = (await start.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message
            .Should()
            .Contain($"of job '{_Broken}' in '{typeof(BrokenJobsModule)}' is invalid")
            .And.NotContain("Configuration '")
            .And.NotContain("These jobs have no failure policy");
    }

    private static IHost _Host(
        Action<JobsOptionsBuilder<TimeJobEntity, CronJobEntity>> configure,
        params (string Key, string Value)[] settings
    )
    {
        return new HostBuilder()
            .UseEnvironment(Headless.EnvironmentNames.Test)
            .ConfigureAppConfiguration(configuration =>
                configuration.AddInMemoryCollection(
                    settings.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value))
                )
            )
            .ConfigureServices(services => services.AddHeadlessJobs(configure))
            .Build();
    }

    private static void _Add(JobsCatalogBuilder catalog, string identity, Func<FailurePolicy>? failurePolicy)
    {
        catalog.AddFunctions(
            new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
            {
                [identity] = new()
                {
                    CronExpression = string.Empty,
                    FailurePolicy = failurePolicy,
                    Priority = JobPriority.Normal,
                    Delegate = static (_, _, _) => Task.CompletedTask,
                    MaxConcurrency = 0,
                },
            }
        );
        catalog.AddDescriptors(
            new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
            {
                [identity] = new(identity, null, string.Empty, JobPriority.Normal, 0),
            }
        );
    }

    public enum HostShape
    {
        EnqueueOnly = 0,
        EnqueueOnlyWithoutInitialization = 1,
        RunsOtherJobsOnly = 2,
    }

    public enum PolicySource
    {
        Declaration = 0,
        Tuning = 1,
        HostDefault = 2,
    }

    // Registers the later identity first, so the message has to sort them.
    public sealed class UndecidedJobsModule : IJobsModule
    {
        private UndecidedJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            _Add(catalog, _Beta, failurePolicy: null);
            _Add(catalog, _Alpha, failurePolicy: null);
            _Add(catalog, _Stated, static () => new NoRetryFailurePolicy());
        }
    }

    public sealed class StatedJobsModule : IJobsModule
    {
        private StatedJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog) =>
            _Add(catalog, _Stated, static () => new NoRetryFailurePolicy());
    }

    public sealed class BrokenJobsModule : IJobsModule
    {
        private BrokenJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog) =>
            _Add(catalog, _Broken, static () => new BrokenFailurePolicy());
    }

    private sealed class BrokenFailurePolicy : FailurePolicy
    {
        protected override void Configure(FailurePolicyBuilder policy) =>
            policy.Delayed(retries: 3, initialDelay: TimeSpan.FromMinutes(10), maxDelay: TimeSpan.FromMinutes(1));
    }
}
