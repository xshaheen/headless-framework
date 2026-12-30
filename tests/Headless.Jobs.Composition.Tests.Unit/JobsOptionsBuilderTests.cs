using System.Reflection;
using Headless.Jobs;
using Headless.Jobs.Provider;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class JobsOptionsBuilderTests
{
    [Fact]
    public void scheduler_long_running_concurrency_defaults_to_four_or_max_concurrency()
    {
        var options = new SchedulerOptionsBuilder { MaxConcurrency = 2 };

        options.MaxLongRunningConcurrency.Should().Be(2);

        options.MaxConcurrency = 16;
        options.MaxLongRunningConcurrency.Should().Be(4);

        options.MaxLongRunningConcurrency = 7;
        options.MaxConcurrency = 1;
        options.MaxLongRunningConcurrency.Should().Be(7);
    }

    private sealed class FakeExceptionHandler : IJobExceptionHandler
    {
        public Task HandleExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        )
        {
            return Task.CompletedTask;
        }

        public Task HandleCanceledExceptionAsync(
            Exception exception,
            Guid jobId,
            JobType jobType,
            CancellationToken cancellationToken = default
        )
        {
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void should_refuse_a_second_durable_store_and_name_both()
    {
        var builder = new JobsOptionsBuilder(
            new JobsExecutionContext(),
            new SchedulerOptionsBuilder(),
            new ServiceCollection()
        );
        var secondConfigured = false;
        builder.RegisterDurableStorageProvider("UseFirstStore", static _ => { });

        var register = () => builder.RegisterDurableStorageProvider("UseSecondStore", _ => secondConfigured = true);

        register.Should().Throw<InvalidOperationException>().WithMessage("*UseFirstStore*UseSecondStore*");
        builder.ExternalProviderConfigServiceAction!.Invoke(new ServiceCollection());
        secondConfigured.Should().BeFalse();
    }

    [Fact]
    public async Task should_use_the_in_memory_store_when_no_durable_store_is_registered()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider();

        provider.GetRequiredService<IJobPersistenceProvider>().Should().BeOfType<JobsInMemoryPersistenceProvider>();
    }

    [Fact]
    public void configure_retries_sets_the_exhaustion_notification()
    {
        var builder = new JobsOptionsBuilder(
            new JobsExecutionContext(),
            new SchedulerOptionsBuilder(),
            new ServiceCollection()
        );
        Func<JobExhaustedContext, CancellationToken, Task> callback = static (_, _) => Task.CompletedTask;

        builder.ConfigureRetries(options =>
        {
            options.OnExhausted = callback;
            options.OnExhaustedTimeout = TimeSpan.FromSeconds(5);
        });

        builder.RetryOptions.OnExhausted.Should().BeSameAs(callback);
        builder.RetryOptions.OnExhaustedTimeout.Should().Be(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void configure_request_json_options_initializes_and_invokes_config()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.ConfigureRequestJsonOptions(options =>
        {
            options.PropertyNameCaseInsensitive = true;
            options.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
        });

        var jsonOptions =
            typeof(JobsOptionsBuilder)
                .GetProperty(
                    nameof(JobsOptionsBuilder.RequestJsonSerializerOptions),
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
                )!
                .GetValue(builder) as JsonSerializerOptions;

        jsonOptions.Should().NotBeNull();
        jsonOptions.PropertyNameCaseInsensitive.Should().BeTrue();
        jsonOptions.DefaultIgnoreCondition.Should().Be(JsonIgnoreCondition.WhenWritingNull);
    }

    [Fact]
    public void use_g_zip_compression_sets_flag()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.UseGZipCompression();

        var flag = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.RequestGZipCompressionEnabled),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        flag.Should().BeOfType<bool>().Which.Should().BeTrue();
    }

    [Fact]
    public void use_g_zip_compression_sets_expanded_size_limit()
    {
        var builder = new JobsOptionsBuilder(
            new JobsExecutionContext(),
            new SchedulerOptionsBuilder(),
            new ServiceCollection()
        );

        builder.UseGZipCompression(1234);

        var limit = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.RequestGZipMaxDecompressedBytes),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        limit.Should().Be(1234);
        var act = () => builder.UseGZipCompression(0);
        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void ignore_seed_defined_cron_jobs_disables_seeding_flag()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.IgnoreSeedDefinedCronJobs();

        var flag = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.SeedDefinedCronJobs),
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        flag.Should().BeOfType<bool>().Which.Should().BeFalse();
    }

    [Fact]
    public void set_exception_handler_sets_handler_type()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.SetExceptionHandler<FakeExceptionHandler>();

        var handlerType =
            typeof(JobsOptionsBuilder)
                .GetProperty(
                    nameof(JobsOptionsBuilder.JobExceptionHandlerType),
                    BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
                )!
                .GetValue(builder) as Type;

        handlerType.Should().Be<FakeExceptionHandler>();
    }

    [Fact]
    public void use_jobs_seeder_time_sets_time_seeder_action()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.UseJobsSeeder(async (ITimeJobManager _) => await Task.CompletedTask);

        var seeder = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.TimeSeederAction),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        seeder.Should().NotBeNull();
    }

    [Fact]
    public void use_jobs_seeder_cron_sets_cron_seeder_action()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.UseJobsSeeder(
            async (ICronJobManager _) =>
            {
                await Task.CompletedTask;
            }
        );

        var seeder = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.CronSeederAction),
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        seeder.Should().NotBeNull();
    }

    [Fact]
    public void configure_scheduler_invokes_delegate()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        builder.ConfigureScheduler(options =>
        {
            options.MaxConcurrency = 42;
            options.NodeId = "test-node";
        });

        schedulerOptions.MaxConcurrency.Should().Be(42);
        schedulerOptions.NodeId.Should().Be("test-node");
    }

    [Fact]
    public void default_node_id_is_machine_name()
    {
        // In-memory single-process identity only; the durable path stamps with Coordination's node@incarnation.
        var schedulerOptions = new SchedulerOptionsBuilder();

        schedulerOptions.NodeId.Should().Be(Environment.MachineName);
    }

    [Fact]
    public void default_scheduler_time_zone_is_utc()
    {
        // Never Local: two fleet nodes with different container timezones would disagree on every zone-less cron
        // definition. Duplicates are prevented by the cron compare-and-advance and the occurrence unique index, but
        // each tick would fire at the zone of whichever node advanced it last and fingerprint sweeps would keep
        // rebasing each other's definitions. The framework's temporal-authority standard forbids the Local default;
        // this pins the contract (invisible on UTC-only dev/CI boxes, which is how it regressed before).
        var schedulerOptions = new SchedulerOptionsBuilder();

        schedulerOptions.SchedulerTimeZone.Should().Be(TimeZoneInfo.Utc);
    }

    [Fact]
    public void cancellation_observation_interval_defaults_to_the_effective_lease_renewal_interval()
    {
        var schedulerOptions = new SchedulerOptionsBuilder
        {
            LeaseDuration = TimeSpan.FromMinutes(3),
            LeaseRenewalInterval = TimeSpan.FromSeconds(45),
        };

        schedulerOptions.ResolveCancellationObservationInterval().Should().Be(TimeSpan.FromSeconds(45));
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(301)]
    public void add_headless_jobs_rejects_an_invalid_cancellation_observation_interval(int seconds)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                    scheduler.CancellationObservationInterval = TimeSpan.FromSeconds(seconds)
                )
            );

        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void add_headless_jobs_rejects_an_undefined_default_missed_run_policy()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.DefaultMissedRunPolicy = (MissedRunPolicy)999)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*DefaultMissedRunPolicy*");
    }

    [Fact]
    public void add_headless_jobs_rejects_an_undefined_default_overlap_policy()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.DefaultOverlapPolicy = (CronOverlapPolicy)999)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*DefaultOverlapPolicy*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void add_headless_jobs_rejects_non_positive_default_missed_run_grace(int graceSeconds)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.DefaultMissedRunGraceSeconds = graceSeconds)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*DefaultMissedRunGraceSeconds*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void add_headless_jobs_rejects_non_positive_fingerprint_sweep_interval(int seconds)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                    scheduler.FingerprintSweepInterval = TimeSpan.FromSeconds(seconds)
                )
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*FingerprintSweepInterval*");
    }

    [Fact]
    public void add_headless_jobs_rejects_fingerprint_sweep_interval_above_the_defer_backoff_cap()
    {
        // The interval doubles as the INITIAL delay of the durable defer backoff, whose ceiling is 24h. Accepting a
        // longer interval makes the defer request itself invalid, so a deterministic definition error would throw out
        // of the quarantine path and — because startup activation is fail-closed — abort host startup.
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                    scheduler.FingerprintSweepInterval =
                        JobsRecoveryDefaults.MaximumStaleFingerprintDeferDelay + TimeSpan.FromSeconds(1)
                )
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*FingerprintSweepInterval*");
    }

    [Fact]
    public void add_headless_jobs_accepts_a_fingerprint_sweep_interval_exactly_at_the_defer_backoff_cap()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler =>
                    scheduler.FingerprintSweepInterval = JobsRecoveryDefaults.MaximumStaleFingerprintDeferDelay
                )
            );

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void add_headless_jobs_rejects_non_positive_fingerprint_sweep_batch_size(int batchSize)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.FingerprintSweepBatchSize = batchSize)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*FingerprintSweepBatchSize*");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void add_headless_jobs_rejects_a_shutdown_timeout_that_is_not_positive(int seconds)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.ShutdownTimeout = TimeSpan.FromSeconds(seconds))
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*ShutdownTimeout*");
    }

    [Fact]
    public void add_headless_jobs_accepts_a_long_shutdown_timeout()
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.ShutdownTimeout = TimeSpan.FromMinutes(30))
            );

        act.Should().NotThrow();
    }

    [Fact]
    public void add_headless_jobs_rejects_a_custom_scheduler_time_zone()
    {
        var services = new ServiceCollection();
        var custom = TimeZoneInfo.CreateCustomTimeZone(
            "Headless.Test.Custom",
            TimeSpan.FromHours(2),
            "Custom",
            "Custom"
        );

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.SchedulerTimeZone = custom)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*SchedulerTimeZone*");
    }

    [Fact]
    public void add_headless_jobs_rejects_a_windows_scheduler_time_zone_id()
    {
        Assert.SkipUnless(
            TimeZoneInfo.TryFindSystemTimeZoneById("Egypt Standard Time", out var windowsZone),
            "This host cannot resolve the Windows time zone id."
        );
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.SchedulerTimeZone = windowsZone)
            );

        act.Should().Throw<InvalidOperationException>().WithMessage("*SchedulerTimeZone*");
    }

    [Theory]
    [InlineData("Africa/Cairo")]
    [InlineData("America/New_York")]
    public void add_headless_jobs_accepts_an_iana_scheduler_time_zone(string timeZoneId)
    {
        var services = new ServiceCollection();
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);

        var act = () =>
            services.AddHeadlessJobs(options =>
                options.ConfigureScheduler(scheduler => scheduler.SchedulerTimeZone = zone)
            );

        act.Should().NotThrow();
    }

    [Fact]
    public void add_headless_jobs_accepts_the_default_utc_scheduler_time_zone()
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessJobs();

        act.Should().NotThrow();
    }

    [Fact]
    public void disable_background_services_sets_flag_to_false()
    {
        var executionContext = new JobsExecutionContext();
        var schedulerOptions = new SchedulerOptionsBuilder();

        var builder = new JobsOptionsBuilder(executionContext, schedulerOptions, new ServiceCollection());

        // Default should be true
        var defaultFlag = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.RegisterBackgroundServices),
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);
        defaultFlag.Should().BeOfType<bool>().Which.Should().BeTrue();

        // After calling DisableBackgroundServices, should be false
        builder.DisableBackgroundServices();

        var flag = typeof(JobsOptionsBuilder)
            .GetProperty(
                nameof(JobsOptionsBuilder.RegisterBackgroundServices),
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly
            )!
            .GetValue(builder);

        flag.Should().BeOfType<bool>().Which.Should().BeFalse();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("billing:eu")]
    public void seed_owner_rejects_a_blank_owner_or_one_containing_a_colon_at_registration(string owner)
    {
        var services = new ServiceCollection();

        var act = () => services.AddHeadlessJobs(jobs => jobs.SeedOwner(owner));

        act.Should().Throw<ArgumentException>();
    }
}
