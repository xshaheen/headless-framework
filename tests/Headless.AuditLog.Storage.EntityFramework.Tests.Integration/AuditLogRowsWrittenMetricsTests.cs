// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;

namespace Tests;

public sealed class AuditLogRowsWrittenMetricsTests : TestBase
{
    private const string _RowsWritten = "headless.audit_log.rows.written";
    private const string _StorageTag = "headless.audit_log.storage";
    private const string _Storage = "entity_framework";

    [Theory]
    [InlineData(AuditContextRegistration.PlainEfCore)]
    [InlineData(AuditContextRegistration.Headless)]
    public async Task should_count_two_explicit_events_when_their_unit_commits(AuditContextRegistration registration)
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: registration);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await factory.RunAsync(
            db,
            async (_, ct) =>
            {
                await auditLog.LogAsync(new() { Action = "pii.revealed" }, ct);
                await auditLog.LogAsync(new() { Action = "report.downloaded" }, ct);
                await db.SaveChangesAsync(ct);
                _RowsCounted(capture).Should().Be(0);
            },
            AbortToken
        );

        // then
        _RowsCounted(capture).Should().Be(2);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
    }

    [Fact]
    public async Task should_count_nothing_when_the_unit_rolls_back()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: AuditContextRegistration.Headless);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        var factory = scope.ServiceProvider.GetRequiredService<IUnitOfWorkFactory>();

        // when
        await using (var unit = await factory.BeginAsync(db, AbortToken))
        {
            await auditLog.LogAsync(new() { Action = "pii.revealed" }, AbortToken);
            await auditLog.LogAsync(new() { Action = "report.downloaded" }, AbortToken);
            db.Orders.Add(_NewOrder());
            await db.SaveChangesAsync(AbortToken);
            await unit.RollbackAsync();
        }

        // then
        _RowsCounted(capture).Should().Be(0);
        (await db.Set<AuditLogEntry>().CountAsync(AbortToken)).Should().Be(0);
    }

    [Fact]
    public async Task should_count_explicit_and_captured_rows_when_a_save_commits_on_its_own()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: AuditContextRegistration.Headless);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        await auditLog.LogAsync(new() { Action = "pii.revealed" }, AbortToken);
        db.Orders.Add(_NewOrder());
        await db.SaveChangesAsync(AbortToken);

        // then
        (await db.Set<AuditLogEntry>().CountAsync(AbortToken))
            .Should()
            .Be(2);
        _RowsCounted(capture).Should().Be(2);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
    }

    [Fact]
    public async Task should_count_rows_only_once_when_the_context_saves_again()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: AuditContextRegistration.Headless);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        await auditLog.LogAsync(new() { Action = "pii.revealed" }, AbortToken);
        await db.SaveChangesAsync(AbortToken);

        // when
        db.Orders.Add(_NewOrder());
        await db.SaveChangesAsync(AbortToken);

        // then
        _RowsCounted(capture).Should().Be(2);
    }

    [Fact]
    public async Task should_not_count_a_row_left_by_a_canceled_save_when_a_later_save_commits()
    {
        // given — a save canceled before it ran, then its row discarded with the tracker
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        await auditLog.LogAsync(new() { Action = "canceled.save" }, AbortToken);
        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();
        var canceledSave = () => db.SaveChangesAsync(canceled.Token);
        await canceledSave.Should().ThrowAsync<OperationCanceledException>();
        db.ChangeTracker.Clear();

        // when
        await auditLog.LogAsync(new() { Action = "later.save" }, AbortToken);
        await db.SaveChangesAsync(AbortToken);

        // then
        (await db.Set<AuditLogEntry>().CountAsync(AbortToken))
            .Should()
            .Be(1);
        _RowsCounted(capture).Should().Be(1);
    }

    [Fact]
    public async Task should_count_rows_a_synchronous_save_commits()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: AuditContextRegistration.Headless);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        await auditLog.LogAsync(new() { Action = "pii.revealed" }, AbortToken);
        db.Orders.Add(_NewOrder());

        // when
        db.SaveChanges();

        // then
        _RowsCounted(capture).Should().Be(2);
    }

    [Fact]
    public async Task should_count_a_standalone_write_once_it_commits()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync();
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var writer = scope.ServiceProvider.GetRequiredService<IAuditLogWriter<AuditTestDbContext>>();

        // when
        await writer.WriteAsync(new() { Action = "authorization.forbidden", Success = false }, AbortToken);

        // then
        _RowsCounted(capture).Should().Be(1);
        capture.Of(_RowsWritten).Should().OnlyContain(m => Equals(m.Tags.GetValueOrDefault(_StorageTag), _Storage));
    }

    [Fact]
    public async Task should_not_count_rows_committed_by_a_transaction_begun_outside_a_unit()
    {
        // given
        var (sp, conn) = await AuditIntegrationFixture.CreateAsync(registration: AuditContextRegistration.Headless);
        await using var _ = conn;
        await using var __ = sp;
        using var capture = TelemetryRecorder.ForMeterFactory(
            sp.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        await using (var transaction = await db.Database.BeginTransactionAsync(AbortToken))
        {
            await auditLog.LogAsync(new() { Action = "pii.revealed" }, AbortToken);
            await db.SaveChangesAsync(AbortToken);
            await transaction.CommitAsync(AbortToken);
        }

        // then
        (await db.Set<AuditLogEntry>().CountAsync(AbortToken))
            .Should()
            .Be(1);
        _RowsCounted(capture).Should().Be(0);
    }

    private static double _RowsCounted(TelemetryRecorder capture) => capture.Of(_RowsWritten).Sum(static m => m.Value);

    private static Order _NewOrder()
    {
        return new Order
        {
            Id = Guid.NewGuid(),
            CustomerName = "Ivan",
            Email = "ivan@example.com",
            Amount = 10m,
        };
    }
}
