// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Metrics;

namespace Tests;

public sealed class AuditLogMetricsTests : IDisposable
{
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();
    private readonly MeterListener _listener = new();
    private readonly ConcurrentQueue<(long Value, string? Storage)> _measurements = new();

    public AuditLogMetricsTests()
    {
        var meterFactory = _services.GetRequiredService<IMeterFactory>();

        // A listener hears every meter in the process, so it listens only to this test's factory.
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (
                ReferenceEquals(instrument.Meter.Scope, meterFactory)
                && string.Equals(instrument.Name, AuditLogMetrics.RowsWrittenName, StringComparison.Ordinal)
            )
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<long>(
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

                _measurements.Enqueue((value, storage));
            }
        );
    }

    public void Dispose()
    {
        _listener.Dispose();
        _services.Dispose();
    }

    [Fact]
    public void should_count_committed_rows_with_the_storage_kind()
    {
        // given
        var metrics = _CreateListenedMetrics();

        // when
        metrics.RowsCommitted(AuditLogMetrics.StoragePostgreSql, 3);

        // then
        _measurements.Should().ContainSingle().Which.Should().Be((3L, AuditLogMetrics.StoragePostgreSql));
    }

    [Fact]
    public void should_record_nothing_for_zero_rows()
    {
        // given
        var metrics = _CreateListenedMetrics();

        // when
        metrics.RowsCommitted(AuditLogMetrics.StorageSqlServer, 0);

        // then
        _measurements.Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_rows_only_when_the_unit_carrying_the_transaction_completes()
    {
        // given
        var metrics = _CreateListenedMetrics();
        var transaction = Substitute.For<DbTransaction>();
        Func<ValueTask>? onCompleted = null;
        var unit = _UnitOn(transaction);
        unit.OnCompleted(Arg.Do<Func<ValueTask>>(work => onCompleted = work));

        // when
        var registered = metrics.CountWhenCommitted(unit, transaction, AuditLogMetrics.StorageSqlServer, 2);
        var countedBeforeCommit = _measurements.Count;
        await onCompleted!();

        // then
        registered.Should().BeTrue();
        countedBeforeCommit.Should().Be(0);
        _measurements.Should().ContainSingle().Which.Should().Be((2L, AuditLogMetrics.StorageSqlServer));
    }

    [Fact]
    public void should_not_count_when_the_unit_carries_another_transaction()
    {
        // given
        var metrics = _CreateListenedMetrics();
        var unit = _UnitOn(Substitute.For<DbTransaction>());

        // when
        var registered = metrics.CountWhenCommitted(
            unit,
            Substitute.For<DbTransaction>(),
            AuditLogMetrics.StoragePostgreSql,
            1
        );

        // then
        registered.Should().BeFalse();
        unit.DidNotReceive().OnCompleted(Arg.Any<Func<ValueTask>>());
    }

    [Fact]
    public void should_not_count_when_no_unit_carries_the_transaction()
    {
        // given
        var metrics = _CreateListenedMetrics();

        // when
        var registered = metrics.CountWhenCommitted(
            unit: null,
            Substitute.For<DbTransaction>(),
            AuditLogMetrics.StoragePostgreSql,
            1
        );

        // then
        registered.Should().BeFalse();
    }

    [Fact]
    public void should_register_nothing_when_nothing_listens()
    {
        // given — the listener never starts, so the counter stays disabled
        var metrics = new AuditLogMetrics(_services.GetRequiredService<IMeterFactory>());
        var transaction = Substitute.For<DbTransaction>();
        var unit = _UnitOn(transaction);

        // when
        var registered = metrics.CountWhenCommitted(unit, transaction, AuditLogMetrics.StoragePostgreSql, 1);

        // then
        metrics.Enabled.Should().BeFalse();
        registered.Should().BeFalse();
        unit.DidNotReceive().OnCompleted(Arg.Any<Func<ValueTask>>());
    }

    [Fact]
    public void should_register_the_metrics_with_the_audit_log()
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessAuditLog();

        // when
        using var provider = services.BuildServiceProvider();

        // then
        provider.GetService<AuditLogMetrics>().Should().NotBeNull();
    }

    [Fact]
    public void should_subscribe_the_audit_log_meter()
    {
        // given
        var builder = Substitute.For<MeterProviderBuilder>();
        builder.AddMeter(Arg.Any<string[]>()).Returns(builder);

        // when
        var returned = builder.AddAuditLogInstrumentation();

        // then
        returned.Should().BeSameAs(builder);
        builder.Received(1).AddMeter(Arg.Is<string[]>(names => names.SequenceEqual(new[] { "Headless.AuditLog" })));
    }

    private AuditLogMetrics _CreateListenedMetrics()
    {
        var metrics = new AuditLogMetrics(_services.GetRequiredService<IMeterFactory>());
        _listener.Start();

        return metrics;
    }

    private static IUnitOfWork _UnitOn(DbTransaction transaction)
    {
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.Transaction.Returns(transaction);
        var unit = Substitute.For<IUnitOfWork>();
        unit.Resource.Returns(resource);

        return unit;
    }
}
