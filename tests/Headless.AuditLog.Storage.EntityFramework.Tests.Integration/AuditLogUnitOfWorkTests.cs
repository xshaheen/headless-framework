// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.Metrics;
using Headless.AuditLog;
using Headless.EntityFramework;
using Headless.Testing;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Tests.Fixture;

namespace Tests;

/// <summary>
/// <see cref="IAuditLog{TContext}.LogAsync(IUnitOfWork, AuditLogWriteRequest, CancellationToken)"/> on EF storage. Each
/// test uses its own database file, because an in-memory SQLite connection reports no data source to compare.
/// </summary>
public sealed class AuditLogUnitOfWorkTests : TestBase
{
    private readonly string _databasePath = Path.Combine(AppContext.BaseDirectory, $"audit-unit-{Guid.NewGuid():N}.db");

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task should_write_and_count_the_row_with_the_unit_without_saving_the_scoped_context(
        bool commit,
        int expectedRows
    )
    {
        // given
        await using var services = await _CreateServicesAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        var note = new ImportedNote { Id = Guid.NewGuid() };

        // when
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, ct) =>
                {
                    var tracked = db.ImportedNotes.Add(note);
                    await auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct);

                    tracked.State.Should().Be(EntityState.Added);
                    (await db.Set<AuditLogEntry>().CountAsync(ct)).Should().Be(1);
                    capture.Of("headless.audit_log.rows.written").Should().BeEmpty();
                    tracked.State = EntityState.Detached;

                    if (!commit)
                    {
                        await unit.RollbackAsync();
                    }
                },
                AbortToken
            );

        // then
        (await _CountRowsAsync(services)).Should().Be(expectedRows);
        capture.Of("headless.audit_log.rows.written").Sum(static m => m.Value).Should().Be(expectedRows);
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task should_write_and_count_the_row_with_a_unit_over_a_raw_connection(bool commit, int expectedRows)
    {
        // given
        await using var services = await _CreateServicesAsync();
        using var capture = TelemetryRecorder.ForMeterFactory(
            services.GetRequiredService<IMeterFactory>(),
            AuditLogDiagnostics.MeterName
        );
        await using var scope = services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        await using var connection = new SqliteConnection(_ConnectionString);

        // when
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                connection,
                async (unit, ct) =>
                {
                    await auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct);
                    capture.Of("headless.audit_log.rows.written").Should().BeEmpty();

                    if (!commit)
                    {
                        await unit.RollbackAsync();
                    }
                },
                AbortToken
            );

        // then
        (await _CountRowsAsync(services)).Should().Be(expectedRows);
        capture.Of("headless.audit_log.rows.written").Sum(static m => m.Value).Should().Be(expectedRows);
    }

    [Fact]
    public async Task should_end_replay_of_a_unit_whose_transaction_someone_else_commits()
    {
        // given
        await using var services = await _CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        await using var connection = new SqliteConnection(_ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(AbortToken);
        await using var unit = services.GetRequiredService<IUnitOfWorkFactory>().Enlist(connection, transaction);

        // when
        await auditLog.LogAsync(unit, new() { Action = "import.completed" }, AbortToken);

        // then
        unit.IsRetryPrevented.Should().BeTrue();
    }

    [Fact]
    public async Task should_write_the_row_once_when_the_units_owner_replays_a_transient_fault()
    {
        // given
        var fault = new FaultFirstAuditSave();
        await using var services = await _CreateServicesAsync(configureContext: options =>
            options.AddInterceptors(fault).ReplaceService<IExecutionStrategyFactory, RetryTransientMarkerFactory>()
        );
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(db, (unit, ct) => auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct), AbortToken);

        // then
        fault.Raised.Should().BeTrue();
        (await _CountRowsAsync(services)).Should().Be(1);
    }

    [Fact]
    public async Task should_write_the_row_once_when_a_fault_after_the_write_replays_the_unit()
    {
        // given
        await using var services = await _CreateServicesAsync(configureContext: static options =>
            options.ReplaceService<IExecutionStrategyFactory, RetryTransientMarkerFactory>()
        );
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();
        var faulted = false;

        // when
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, ct) =>
                {
                    await auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct);

                    if (!faulted)
                    {
                        faulted = true;

                        throw new TransientMarkerException();
                    }
                },
                AbortToken
            );

        // then
        faulted.Should().BeTrue();
        (await _CountRowsAsync(services)).Should().Be(1);
    }

    [Fact]
    public async Task should_write_nothing_when_an_enricher_fails_and_leave_the_unit_usable()
    {
        // given
        await using var services = await _CreateServicesAsync(configureServices: static services =>
            services.AddSingleton<IAuditLogEntryEnricher, RefusingEnricher>()
        );
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                db,
                async (unit, ct) =>
                {
                    var refused = () => auditLog.LogAsync(unit, new() { Action = RefusingEnricher.Refused }, ct);
                    await refused.Should().ThrowAsync<InvalidOperationException>().WithMessage("no category");
                    await auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct);
                },
                AbortToken
            );

        // then
        (await _ActionsAsync(services)).Should().Equal("import.completed");
    }

    [Fact]
    public async Task should_refuse_a_unit_without_a_relational_transaction()
    {
        // given
        await using var services = await _CreateServicesAsync();
        await using var scope = services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when
        var act = () =>
            services
                .GetRequiredService<IUnitOfWorkFactory>()
                .RunAsync((unit, ct) => auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct), AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no relational resource*");
        (await _CountRowsAsync(services)).Should().Be(0);
    }

    [Fact]
    public async Task should_write_nothing_in_any_unit_when_the_audit_log_is_disabled()
    {
        // given
        await using var services = await _CreateServicesAsync(options => options.IsEnabled = false);
        await using var scope = services.CreateAsyncScope();
        var auditLog = scope.ServiceProvider.GetRequiredService<IAuditLog<AuditTestDbContext>>();

        // when - a unit the row could not join is not even checked
        await services
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync((unit, ct) => auditLog.LogAsync(unit, new() { Action = "import.completed" }, ct), AbortToken);

        // then
        (await _CountRowsAsync(services)).Should().Be(0);
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        File.Delete(_databasePath);
        await base.DisposeAsyncCore();
    }

    private string _ConnectionString => $"Data Source={_databasePath};Pooling=False";

    private async Task<ServiceProvider> _CreateServicesAsync(
        Action<AuditLogOptions>? configure = null,
        Action<IServiceCollection>? configureServices = null,
        Action<DbContextOptionsBuilder>? configureContext = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDbContext<AuditTestDbContext>(options =>
        {
            options.UseSqlite(_ConnectionString);
            configureContext?.Invoke(options);
        });
        services.AddHeadlessAuditLog(setup =>
        {
            setup.ConfigureOptions(options => configure?.Invoke(options));
            setup.UseEntityFramework<AuditTestDbContext>();
        });
        configureServices?.Invoke(services);

        var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AuditTestDbContext>().Database.EnsureCreatedAsync(AbortToken);

        return provider;
    }

    private static async Task<List<string>> _ActionsAsync(ServiceProvider services)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AuditTestDbContext>();

        return await db.Set<AuditLogEntry>().Select(entry => entry.Action).ToListAsync(AbortToken);
    }

    private static async Task<int> _CountRowsAsync(ServiceProvider services) => (await _ActionsAsync(services)).Count;

    private sealed class TransientMarkerException() : Exception("transient");

    private sealed class FaultFirstAuditSave : SaveChangesInterceptor
    {
        public bool Raised { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            if (!Raised && eventData.Context!.ChangeTracker.Entries<AuditLogEntry>().Any())
            {
                Raised = true;

                throw new TransientMarkerException();
            }

            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    private sealed class RetryTransientMarkerFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new RetryTransientMarker(dependencies);
    }

    private sealed class RetryTransientMarker(ExecutionStrategyDependencies dependencies)
        : ExecutionStrategy(dependencies, maxRetryCount: 1, maxRetryDelay: TimeSpan.Zero)
    {
        protected override bool ShouldRetryOn(Exception exception) => exception is TransientMarkerException;
    }

    private sealed class RefusingEnricher : IAuditLogEntryEnricher
    {
        public const string Refused = "import.refused";

        public void Enrich(EntityEntry<AuditLogEntry> entry)
        {
            if (entry.Entity.Action is Refused)
            {
                throw new InvalidOperationException("no category");
            }
        }
    }
}
