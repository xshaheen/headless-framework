// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AuditLog;
using Headless.AuditLog.PostgreSql;
using Headless.AuditLog.PostgreSql.EntityFramework;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Tests;

public sealed class PostgreSqlAuditLogPartitionsHealthCheckTests : TestBase
{
    [Fact]
    public void should_compute_expected_months_with_one_day_rollover_grace()
    {
        // Mid-month: current + 2 months ahead = May, June, July.
        var midMonth = new DateTimeOffset(2031, 5, 10, 12, 0, 0, TimeSpan.Zero);
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(midMonth, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(2031, 5, 1), new DateOnly(2031, 6, 1), new DateOnly(2031, 7, 1));

        // First day of June (within 24h of May): last expected month is May + 2 = July (not August yet).
        var firstOfMonth = new DateTimeOffset(2031, 6, 1, 6, 0, 0, TimeSpan.Zero);
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(firstOfMonth, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(2031, 6, 1), new DateOnly(2031, 7, 1));

        // Zero months ahead still expects the current month even on the 1st of the month.
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(firstOfMonth, monthsAhead: 0)
            .Should()
            .Equal(new DateOnly(2031, 6, 1));

        PostgreSqlAuditLogPartitionHorizon
            .PartitionName("audit_logs", new DateOnly(2031, 6, 1))
            .Should()
            .Be("audit_logs_2031_06");
    }

    [Fact]
    public void should_compute_expected_months_at_min_and_max_date_boundaries_without_overflow()
    {
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(DateTimeOffset.MinValue, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(1, 1, 1), new DateOnly(1, 2, 1), new DateOnly(1, 3, 1));

        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(new DateTimeOffset(9999, 12, 15, 0, 0, 0, TimeSpan.Zero), monthsAhead: 0)
            .Should()
            .Equal(new DateOnly(9999, 12, 1));

        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(new DateTimeOffset(9999, 11, 15, 0, 0, 0, TimeSpan.Zero), monthsAhead: 6)
            .Should()
            .Equal(new DateOnly(9999, 11, 1), new DateOnly(9999, 12, 1));
    }

    [Fact]
    public void should_compute_expected_months_for_non_utc_offsets_near_min_and_max_boundaries()
    {
        // UTC instant is 0001-01-02T00:00:00Z (24h after MinValue), while local clock time is 12h after DateTime.MinValue.
        var negativeOffsetAtRollover = new DateTimeOffset(1, 1, 1, 12, 0, 0, TimeSpan.FromHours(-12));
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(negativeOffsetAtRollover, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(1, 1, 1), new DateOnly(1, 2, 1), new DateOnly(1, 3, 1));

        // UTC instant is 0001-01-01T13:00:00Z (< 1 day after MinValue).
        var negativeOffsetWithinGrace = new DateTimeOffset(1, 1, 1, 1, 0, 0, TimeSpan.FromHours(-12));
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(negativeOffsetWithinGrace, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(1, 1, 1), new DateOnly(1, 2, 1), new DateOnly(1, 3, 1));

        // Positive offset near MaxValue whose UTC instant is 9999-12-31T00:00:00Z.
        var positiveOffsetNearMax = new DateTimeOffset(9999, 12, 31, 12, 0, 0, TimeSpan.FromHours(12));
        PostgreSqlAuditLogPartitionHorizon
            .ExpectedMonths(positiveOffsetNearMax, monthsAhead: 2)
            .Should()
            .Equal(new DateOnly(9999, 12, 1));
    }

    [Fact]
    public void should_detect_audit_table_and_partition_write_failures_only()
    {
        var tableFault = new PostgresException(
            "refused",
            "ERROR",
            "ERROR",
            "23514",
            schemaName: "headless",
            tableName: "audit_logs"
        );
        var partitionFault = new PostgresException(
            "refused",
            "ERROR",
            "ERROR",
            "42501",
            schemaName: "headless",
            tableName: "audit_logs_2031_05"
        );
        var wrappedFault = new DbUpdateException("save failed", partitionFault);
        var otherTableFault = new PostgresException(
            "unique",
            "ERROR",
            "ERROR",
            "23505",
            schemaName: "headless",
            tableName: "users"
        );
        var prefixSiblingTableFault = new PostgresException(
            "unique",
            "ERROR",
            "ERROR",
            "23505",
            schemaName: "headless",
            tableName: "audit_logs_archive"
        );
        var defaultPartitionFault = new PostgresException(
            "refused",
            "ERROR",
            "ERROR",
            "42501",
            schemaName: "headless",
            tableName: "audit_logs_default"
        );
        var otherSchemaFault = new PostgresException(
            "refused",
            "ERROR",
            "ERROR",
            "23514",
            schemaName: "public",
            tableName: "audit_logs"
        );

        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(tableFault, "headless", "audit_logs")
            .Should()
            .BeTrue();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(partitionFault, "headless", "audit_logs")
            .Should()
            .BeTrue();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(defaultPartitionFault, "headless", "audit_logs")
            .Should()
            .BeTrue();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(wrappedFault, "headless", "audit_logs")
            .Should()
            .BeTrue();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(otherTableFault, "headless", "audit_logs")
            .Should()
            .BeFalse();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(prefixSiblingTableFault, "headless", "audit_logs")
            .Should()
            .BeFalse();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(otherSchemaFault, "headless", "audit_logs")
            .Should()
            .BeFalse();
        PostgreSqlAuditWriteFailureInterceptor
            .IsAuditWriteFailure(new InvalidOperationException("other"), "headless", "audit_logs")
            .Should()
            .BeFalse();
    }

    [Fact]
    public async Task should_log_critical_when_interceptor_observes_audit_table_write_failure()
    {
        using var logs = new RecordingLoggerProvider();
        var interceptor = new PostgreSqlAuditWriteFailureInterceptor(
            Options.Create(new AuditLogStorageOptions { Schema = "headless", TableName = "audit_logs" }),
            logs.CreateLogger<PostgreSqlAuditWriteFailureInterceptor>()
        );
        var partitionFault = new PostgresException(
            "no partition",
            "ERROR",
            "ERROR",
            "23514",
            schemaName: "headless",
            tableName: "audit_logs_2031_05"
        );
        var appFault = new PostgresException(
            "unique",
            "ERROR",
            "ERROR",
            "23505",
            schemaName: "public",
            tableName: "orders"
        );

        var auditEvent = _ErrorEvent(new DbUpdateException("failed", partitionFault));
        var appEvent = _ErrorEvent(new DbUpdateException("failed", appFault));

        interceptor.SaveChangesFailed(appEvent);
        await interceptor.SaveChangesFailedAsync(appEvent, AbortToken);
        logs.Entries.Should().BeEmpty();

        interceptor.SaveChangesFailed(auditEvent);
        await interceptor.SaveChangesFailedAsync(auditEvent, AbortToken);
        logs.Entries.Should().HaveCount(2);
        logs.Entries.Should()
            .OnlyContain(static e => e.Level == LogLevel.Critical && e.EventId.Name == "AuditWriteFailed");
    }

    [Fact]
    public void should_resolve_public_schema_when_audit_log_entry_is_mapped_with_no_schema()
    {
        using var logs = new RecordingLoggerProvider();
        var storageOptions = Options.Create(
            new AuditLogStorageOptions { Schema = "headless", TableName = "audit_log_entries" }
        );
        var interceptor = new PostgreSqlAuditWriteFailureInterceptor(
            storageOptions,
            logs.CreateLogger<PostgreSqlAuditWriteFailureInterceptor>()
        );
        var services = new ServiceCollection();
        services.AddSingleton(storageOptions);
        services.AddDbContext<PublicSchemaAuditDbContext>(o => o.UseNpgsql("Host=127.0.0.1;Database=audit"));
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PublicSchemaAuditDbContext>();

        var publicFault = new PostgresException(
            "no partition",
            "ERROR",
            "ERROR",
            "23514",
            schemaName: "public",
            tableName: "audit_log_entries_2031_05"
        );
        var definition = new EventDefinition(
            Substitute.For<ILoggingOptions>(),
            CoreEventId.SaveChangesFailed,
            LogLevel.Error,
            nameof(CoreEventId.SaveChangesFailed),
            _ => static (_, _) => { }
        );
        var eventData = new DbContextErrorEventData(
            definition,
            static (_, _) => string.Empty,
            db,
            new DbUpdateException("failed", publicFault)
        );

        interceptor.SaveChangesFailed(eventData);

        logs.Entries.Should().ContainSingle(e => e.Level == LogLevel.Critical && e.EventId.Name == "AuditWriteFailed");
    }

    [Fact]
    public async Task should_register_health_checks_and_sanitize_connection_failures()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AuditDbContext>(o =>
            o.UseNpgsql("Host=127.0.0.1;Port=1;Database=audit;Username=postgres;Password=secret-pw;Timeout=1")
        );
        services.AddHeadlessAuditLog(setup => setup.UsePostgreSqlEntityFramework<AuditDbContext>());
        services.AddHealthChecks().AddPostgreSqlAuditLogPartitions<AuditDbContext>(tags: ["db"]);

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value;
        var registration = options.Registrations.Should().ContainSingle().Which;

        registration.Name.Should().Be(AuditLogPostgreSqlHealthChecksExtensions.DefaultPartitionsCheckName);
        registration.Tags.Should().Equal("db");

        // Interceptor is auto-registered via UsePostgreSqlEntityFramework<TContext>().
        provider.GetServices<IInterceptor>().Should().Contain(static i => i is PostgreSqlAuditWriteFailureInterceptor);

        var result = await registration
            .Factory(provider)
            .CheckHealthAsync(new HealthCheckContext { Registration = registration }, AbortToken);

        result.Status.Should().Be(HealthStatus.Unhealthy);
        result.Description.Should().Be(PostgreSqlAuditLogPartitionHorizon.ProbeFailedDescription);
        result.Description.Should().NotContain("secret-pw");
    }

    [Fact]
    public void should_reject_invalid_health_check_registration_arguments()
    {
        var services = new ServiceCollection();
        var builder = services.AddHealthChecks();

        var nullBuilderEf = () =>
            AuditLogPostgreSqlEfHealthChecksExtensions.AddPostgreSqlAuditLogPartitions<AuditDbContext>(null!);
        var blankNameEf = () => builder.AddPostgreSqlAuditLogPartitions<AuditDbContext>(name: "  ");
        var nullBuilderRaw = () => AuditLogPostgreSqlHealthChecksExtensions.AddPostgreSqlAuditLogPartitions(null!);
        var blankNameRaw = () => builder.AddPostgreSqlAuditLogPartitions(name: "  ");

        nullBuilderEf.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        blankNameEf.Should().Throw<ArgumentException>().WithParameterName("name");
        nullBuilderRaw.Should().Throw<ArgumentNullException>().WithParameterName("builder");
        blankNameRaw.Should().Throw<ArgumentException>().WithParameterName("name");
    }

    private static DbContextErrorEventData _ErrorEvent(Exception exception)
    {
        var definition = new EventDefinition(
            Substitute.For<ILoggingOptions>(),
            CoreEventId.SaveChangesFailed,
            LogLevel.Error,
            nameof(CoreEventId.SaveChangesFailed),
            _ => static (_, _) => { }
        );

        return new DbContextErrorEventData(definition, static (_, _) => string.Empty, context: null!, exception);
    }

    private sealed class AuditDbContext(DbContextOptions<AuditDbContext> options) : DbContext(options);

    private sealed class PublicSchemaAuditDbContext(DbContextOptions<PublicSchemaAuditDbContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ConfigureHeadlessAuditLog(this);
            modelBuilder.Entity<AuditLogEntry>().ToTable("audit_log_entries", schema: null);
        }
    }
}
