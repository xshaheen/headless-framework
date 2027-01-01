// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Verifies per-job execution timeout resolution across all four configuration levels
/// (<c>Headless:Jobs:Jobs:{identity}:Timeout</c> &gt; <c>Tune</c> &gt; <c>[Job(TimeoutSeconds)]</c> &gt;
/// <c>DefaultTimeout</c>), explicit opt-out from a host default, and startup validation of invalid values.
/// </summary>
public sealed class JobExecutionTimeoutResolutionTests : TestBase
{
    private const string _Unset = "timeout.unset";
    private const string _Declared = "timeout.declared";
    private const string _DeclaredOff = "timeout.declared-off";

    [Fact]
    public async Task should_default_to_no_timeout_when_unset_everywhere()
    {
        await using var provider = _Provider();
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().BeNull();
        registry.GetExecutionTimeout(_Declared).Should().Be(TimeSpan.FromSeconds(30));
        registry.GetExecutionTimeout(_DeclaredOff).Should().BeNull();
    }

    [Fact]
    public async Task should_apply_host_default_to_unset_jobs_and_honor_attribute_opt_out()
    {
        await using var provider = _Provider(options => options.DefaultTimeout(TimeSpan.FromMinutes(2)));
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().Be(TimeSpan.FromMinutes(2));
        registry.GetExecutionTimeout(_Declared).Should().Be(TimeSpan.FromSeconds(30));
        registry.GetExecutionTimeout(_DeclaredOff).Should().BeNull();
    }

    [Fact]
    public async Task should_allow_clearing_host_default_with_null()
    {
        await using var provider = _Provider(options =>
            options.DefaultTimeout(TimeSpan.FromMinutes(2)).DefaultTimeout(null)
        );
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().BeNull();
        registry.GetExecutionTimeout(_Declared).Should().Be(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task should_override_attribute_and_default_with_tune_and_no_timeout()
    {
        await using var provider = _Provider(options =>
            options
                .DefaultTimeout(TimeSpan.FromMinutes(5))
                .Tune(_Unset, job => job.Timeout(TimeSpan.FromSeconds(10)))
                .Tune(_Declared, job => job.NoTimeout())
                .Tune(_DeclaredOff, job => job.Timeout(TimeSpan.FromSeconds(15)))
        );
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().Be(TimeSpan.FromSeconds(10));
        registry.GetExecutionTimeout(_Declared).Should().BeNull();
        registry.GetExecutionTimeout(_DeclaredOff).Should().Be(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task should_apply_last_tune_call_when_tuned_multiple_times()
    {
        await using var provider = _Provider(options =>
            options
                .Tune(_Unset, job => job.Timeout(TimeSpan.FromSeconds(10)))
                .Tune(_Unset, job => job.Timeout(TimeSpan.FromSeconds(45)))
                .Tune(_Declared, job => job.Timeout(TimeSpan.FromSeconds(10)))
                .Tune(_Declared, job => job.NoTimeout())
        );
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().Be(TimeSpan.FromSeconds(45));
        registry.GetExecutionTimeout(_Declared).Should().BeNull();
    }

    [Fact]
    public async Task should_let_configuration_override_tune_attribute_and_default_including_none()
    {
        await using var provider = _Provider(
            options =>
                options
                    .DefaultTimeout(TimeSpan.FromMinutes(5))
                    .Tune(_Unset, job => job.Timeout(TimeSpan.FromSeconds(10)))
                    .Tune(_Declared, job => job.Timeout(TimeSpan.FromSeconds(20))),
            configuration: _Configuration(
                ($"Headless:Jobs:Jobs:{_Unset}:Timeout", "00:01:15"),
                ($"Headless:Jobs:Jobs:{_Declared}:Timeout", "none"),
                ($"Headless:Jobs:Jobs:{_DeclaredOff}:Timeout", "00:00:00.500")
            )
        );
        var registry = provider.GetRequiredService<JobFunctionRegistry>();

        registry.GetExecutionTimeout(_Unset).Should().Be(TimeSpan.FromSeconds(75));
        registry.GetExecutionTimeout(_Declared).Should().BeNull();
        registry.GetExecutionTimeout(_DeclaredOff).Should().Be(TimeSpan.FromMilliseconds(500));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-1000)]
    public void should_reject_non_positive_timeout_on_tune_and_default(int milliseconds)
    {
        var services = new ServiceCollection();
        var invalid = TimeSpan.FromMilliseconds(milliseconds);

        var actDefault = () => services.AddHeadlessJobs(o => o.DefaultTimeout(invalid));
        var actTune = () => services.AddHeadlessJobs(o => o.Tune(_Unset, j => j.Timeout(invalid)));

        actDefault.Should().Throw<ArgumentOutOfRangeException>();
        actTune.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_reject_infinite_and_over_max_timeout_on_tune_and_default()
    {
        var services = new ServiceCollection();

        var actInfiniteDefault = () => services.AddHeadlessJobs(o => o.DefaultTimeout(Timeout.InfiniteTimeSpan));
        var actInfiniteTune = () =>
            services.AddHeadlessJobs(o => o.Tune(_Unset, j => j.Timeout(Timeout.InfiniteTimeSpan)));
        var actTooLargeDefault = () => services.AddHeadlessJobs(o => o.DefaultTimeout(TimeSpan.FromDays(31)));
        var actTooLargeTune = () =>
            services.AddHeadlessJobs(o => o.Tune(_Unset, j => j.Timeout(TimeSpan.FromDays(31))));

        actInfiniteDefault.Should().Throw<ArgumentOutOfRangeException>();
        actInfiniteTune.Should().Throw<ArgumentOutOfRangeException>();
        actTooLargeDefault.Should().Throw<ArgumentOutOfRangeException>();
        actTooLargeTune.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:05")]
    [InlineData("31.00:00:00")]
    [InlineData("30")]
    [InlineData("5")]
    [InlineData("not-a-timeout")]
    [InlineData("")]
    public async Task should_fail_startup_on_invalid_configured_timeout(string rawValue)
    {
        await using var provider = _Provider(
            configuration: _Configuration(($"Headless:Jobs:Jobs:{_Unset}:Timeout", rawValue))
        );

        var act = () => provider.GetRequiredService<JobFunctionRegistry>();

        act.Should().Throw<InvalidOperationException>().WithMessage($"*Headless:Jobs:Jobs:{_Unset}:Timeout*");
    }

    [Fact]
    public async Task should_fail_startup_on_invalid_declared_registration_timeout_even_when_tuned()
    {
        var services = new ServiceCollection();
        services.AddHeadlessJobs(options =>
            options
                .AddModule<InvalidTimeoutModule>()
                .Tune("timeout.invalid-raw", j => j.Timeout(TimeSpan.FromSeconds(5)))
                .DisableBackgroundServices()
                .DisableStartupInitialization()
        );
        await using var provider = services.BuildServiceProvider();

        var act = () => provider.GetRequiredService<JobFunctionRegistry>();

        act.Should().Throw<InvalidOperationException>().WithMessage("*timeout.invalid-raw*");
    }

    private static ServiceProvider _Provider(
        Action<JobsOptionsBuilder>? configure = null,
        IConfiguration? configuration = null
    )
    {
        var services = new ServiceCollection();
        if (configuration is not null)
        {
            services.AddSingleton(configuration);
        }

        services.AddHeadlessJobs(options =>
        {
            options.AddModule<TimeoutTestModule>();
            options.DisableBackgroundServices().DisableStartupInitialization();
            configure?.Invoke(options);
        });

        return services.BuildServiceProvider();
    }

    private static IConfiguration _Configuration(params (string Key, string? Value)[] entries) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(entries.Select(x => new KeyValuePair<string, string?>(x.Key, x.Value)))
            .Build();

    private sealed class TimeoutTestModule : IJobsModule
    {
        public static void Register(JobsCatalogBuilder catalog)
        {
            JobFunctionDelegate noop = static (_, _, _) => Task.FromResult(Result.Success);
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_Unset] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = noop,
                        MaxConcurrency = 0,
                    },
                    [_Declared] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = noop,
                        MaxConcurrency = 0,
                        ExecutionTimeout = TimeSpan.FromSeconds(30),
                    },
                    [_DeclaredOff] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = noop,
                        MaxConcurrency = 0,
                        ExecutionTimeout = TimeSpan.Zero,
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_Unset] = new(_Unset, null, string.Empty, JobPriority.Normal, 0),
                    [_Declared] = new(_Declared, null, string.Empty, JobPriority.Normal, 0),
                    [_DeclaredOff] = new(_DeclaredOff, null, string.Empty, JobPriority.Normal, 0),
                }
            );
        }
    }

    private sealed class InvalidTimeoutModule : IJobsModule
    {
        public static void Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    ["timeout.invalid-raw"] = new()
                    {
                        CronExpression = string.Empty,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                        ExecutionTimeout = TimeSpan.FromSeconds(-5),
                    },
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    ["timeout.invalid-raw"] = new("timeout.invalid-raw", null, string.Empty, JobPriority.Normal, 0),
                }
            );
        }
    }
}
