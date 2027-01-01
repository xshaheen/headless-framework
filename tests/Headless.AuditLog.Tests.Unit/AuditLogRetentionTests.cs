// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

public sealed class AuditLogRetentionTests : TestBase
{
    [Fact]
    public void should_default_retention_window_to_null_so_compliance_data_is_opt_in()
    {
        var options = new AuditLogRetentionOptions();

        options.Window.Should().BeNull();
        options.BatchSize.Should().Be(RetentionBatchOptions.DefaultBatchSize);
        options.MaxBatchesPerRun.Should().Be(RetentionBatchOptions.DefaultMaxBatchesPerRun);
        options.MaxRunDuration.Should().Be(RetentionBatchOptions.DefaultMaxRunDuration);
    }

    [Fact]
    public void should_reject_window_shorter_than_storage_minimum_retention_at_startup()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(new NoopStorageExtension());
            setup.ConfigureStorage(o => o.MinimumRetention = TimeSpan.FromDays(90));
            setup.ConfigureRetention(o => o.Window = TimeSpan.FromDays(30));
        });

        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<AuditLogRetentionOptions>>();

        // when & then
        options
            .Invoking(o => o.Value)
            .Should()
            .Throw<OptionsValidationException>()
            .Which.Failures.Should()
            .Contain(failure => failure.Contains("MinimumRetention", StringComparison.Ordinal));
    }

    [Fact]
    public void should_accept_window_greater_than_or_equal_to_storage_minimum_retention()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(new NoopStorageExtension());
            setup.ConfigureStorage(o => o.MinimumRetention = TimeSpan.FromDays(90));
            setup.ConfigureRetention(o => o.Window = TimeSpan.FromDays(90));
        });

        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<AuditLogRetentionOptions>>().Value;

        // then
        options.Window.Should().Be(TimeSpan.FromDays(90));
    }

    [Theory]
    [InlineData(0, 500, 20, 30, false)]
    [InlineData(-1, 500, 20, 30, false)]
    [InlineData(36_501, 500, 20, 30, false)]
    [InlineData(30, 0, 20, 30, false)]
    [InlineData(30, 4_001, 20, 30, false)]
    [InlineData(30, 500, 0, 30, false)]
    [InlineData(30, 500, 1_001, 30, false)]
    [InlineData(30, 500, 20, 0, false)]
    [InlineData(30, 500, 20, 601, false)]
    [InlineData(30, 500, 20, 30, true)]
    public void should_validate_retention_option_bounds(
        int windowDays,
        int batchSize,
        int maxBatches,
        int maxRunDurationSeconds,
        bool expectedValid
    )
    {
        var validator = new AuditLogRetentionOptionsValidator();
        var options = new AuditLogRetentionOptions
        {
            Window = TimeSpan.FromDays(windowDays),
            BatchSize = batchSize,
            MaxBatchesPerRun = maxBatches,
            MaxRunDuration = TimeSpan.FromSeconds(maxRunDurationSeconds),
        };

        validator.Validate(options).IsValid.Should().Be(expectedValid);
    }

    [Fact]
    public async Task should_keep_retention_target_disabled_when_window_is_null()
    {
        // given
        var retention = Substitute.For<IAuditLogRetention<object>>();
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
            setup.RegisterExtension(new FakeStorageExtension(new AuditLogRetentionExecutor<object>(retention)))
        );
        await using var provider = services.BuildServiceProvider();

        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.Outcomes.Should().ContainSingle().Which.Status.Should().Be(RetentionTargetStatus.Skipped);
        await retention.DidNotReceiveWithAnyArgs().PurgeAsync(default, default, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_drain_bounded_batches_through_retention_runner_when_window_is_configured()
    {
        // given
        var retention = Substitute.For<IAuditLogRetention<object>>();
        retention.PurgeAsync(TimeSpan.FromDays(180), 250, Arg.Any<CancellationToken>()).Returns(250, 250, 250);
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(new FakeStorageExtension(new AuditLogRetentionExecutor<object>(retention)));
            setup.ConfigureRetention(o =>
            {
                o.Window = TimeSpan.FromDays(180);
                o.BatchSize = 250;
                o.MaxBatchesPerRun = 2;
            });
        });

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var result = await runner.RunAsync(AuditLogRetentionTarget.TargetName, AbortToken);

        // then
        result.Status.Should().Be(RetentionTargetStatus.Succeeded);
        result.DeletedCount.Should().Be(500);
        result.BatchesExecuted.Should().Be(2);
        result.HasMore.Should().BeTrue();
        await retention.Received(2).PurgeAsync(TimeSpan.FromDays(180), 250, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_drop_months_instead_of_purging_rows_only_when_partitioned(bool partitioned)
    {
        // given
        var retention = Substitute.For<IAuditLogRetention<object>>();
        retention.PurgeAsync(default, default, Arg.Any<CancellationToken>()).ReturnsForAnyArgs(3);
        var partitions = new FakePartitions(partitioned);
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(
                new FakeStorageExtension(new AuditLogRetentionExecutor<object>(retention), partitions)
            );
            setup.ConfigureRetention(o => o.Window = TimeSpan.FromDays(180));
        });
        await using var provider = services.BuildServiceProvider();

        // when
        var summary = await provider.GetRequiredService<IRetentionRunner>().RunAllAsync(AbortToken);

        // then
        summary
            .Outcomes.Select(o => (o.Name, o.Status, o.DeletedCount, o.DroppedPartitionCount))
            .Should()
            .Equal(
                ("audit_log.partitions", RetentionTargetStatus.Succeeded, 0, 0),
                ("audit_log", RetentionTargetStatus.Succeeded, partitioned ? 0 : 3, partitioned ? 2 : 0)
            );
        partitions.Calls.Should().Equal(partitioned ? ["ensure", "drop 180.00:00:00"] : []);
    }

    [Fact]
    public void should_bind_retention_options_from_canonical_section_and_overloads()
    {
        // given
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["Headless:AuditLog:Retention:Window"] = "90.00:00:00",
                    ["Headless:AuditLog:Retention:BatchSize"] = "300",
                    ["Headless:AuditLog:Retention:MaxBatchesPerRun"] = "10",
                    ["Headless:AuditLog:Retention:MaxRunDuration"] = "00:01:00",
                }
            )
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(new NoopStorageExtension());
            setup.ConfigureRetention();
            setup.ConfigureRetention(configuration.GetSection(AuditLogRetentionOptions.SectionPath));
            setup.ConfigureRetention((o, _) => o.MaxBatchesPerRun = 12);
        });

        using var provider = services.BuildServiceProvider();

        // when
        var options = provider.GetRequiredService<IOptions<AuditLogRetentionOptions>>().Value;

        // then
        options.Window.Should().Be(TimeSpan.FromDays(90));
        options.BatchSize.Should().Be(300);
        options.MaxBatchesPerRun.Should().Be(12);
        options.MaxRunDuration.Should().Be(TimeSpan.FromMinutes(1));
    }

    [Fact]
    public void should_count_purged_rows_with_storage_tag_and_ignore_zero()
    {
        // given
        using var services = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var meterFactory = services.GetRequiredService<IMeterFactory>();
        var measurements = new ConcurrentQueue<(long Value, string? Storage)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Name, AuditLogMetrics.RowsPurgedName, StringComparison.Ordinal)
            )
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (_, value, tags, _) =>
            {
                string? storage = null;
                foreach (var tag in tags)
                {
                    if (string.Equals(tag.Key, AuditLogMetrics.TagStorage, StringComparison.Ordinal))
                    {
                        storage = tag.Value as string;
                    }
                }

                measurements.Enqueue((value, storage));
            }
        );

        var metrics = new AuditLogMetrics(meterFactory);
        listener.Start();

        // when
        metrics.RowsPurged(AuditLogMetrics.StoragePostgreSql, 0);
        metrics.RowsPurged(AuditLogMetrics.StoragePostgreSql, 42);
        metrics.RowsPurged(AuditLogMetrics.StorageEntityFramework, 7);

        // then
        measurements
            .Should()
            .Equal((42L, AuditLogMetrics.StoragePostgreSql), (7L, AuditLogMetrics.StorageEntityFramework));
    }

    [Fact]
    public async Task should_fail_target_when_window_is_configured_without_storage_retention_executor()
    {
        // given: custom storage extension that registers no IAuditLogRetentionExecutor
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog(setup =>
        {
            setup.RegisterExtension(new NoopStorageExtension());
            setup.ConfigureRetention(o => o.Window = TimeSpan.FromDays(90));
        });

        await using var provider = services.BuildServiceProvider();
        var runner = provider.GetRequiredService<IRetentionRunner>();

        // when
        var summary = await runner.RunAllAsync(AbortToken);

        // then
        summary.HasFailures.Should().BeTrue();
        var outcome = summary.Outcomes.Should().ContainSingle().Subject;
        outcome.Name.Should().Be(AuditLogRetentionTarget.TargetName);
        outcome.Status.Should().Be(RetentionTargetStatus.Failed);
        outcome.Error.Should().BeOfType<InvalidOperationException>();
    }

    private sealed class NoopStorageExtension : IAuditLogStorageOptionsExtension
    {
        public void AddServices(IServiceCollection services) { }
    }

    private sealed class FakePartitions(bool partitioned) : IAuditLogPartitionsExecutor
    {
        public List<string> Calls { get; } = [];

        public bool CanBePartitioned => true;

        public Task<bool> IsPartitionedAsync(CancellationToken cancellationToken) => Task.FromResult(partitioned);

        public Task<int> EnsureAsync(CancellationToken cancellationToken)
        {
            Calls.Add("ensure");

            return Task.FromResult(4);
        }

        public Task<int> DropExpiredAsync(TimeSpan olderThan, CancellationToken cancellationToken)
        {
            Calls.Add($"drop {olderThan}");

            return Task.FromResult(2);
        }
    }

    private sealed class FakeStorageExtension(
        IAuditLogRetentionExecutor executor,
        IAuditLogPartitionsExecutor? partitions = null
    ) : IAuditLogStorageOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddSingleton(executor);

            if (partitions is not null)
            {
                services.AddSingleton(partitions);
                services.AddRetentionTarget<AuditLogPartitionsRetentionTarget>();
            }
        }
    }
}
