// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// <c>DbContextMigrationsProvisioner</c> owns the <see cref="AsyncServiceScope"/> it creates per operation and must
/// dispose that scope even when a factory-created <see cref="DbContext"/> throws during <c>DisposeAsync</c>, without
/// masking the context's disposal exception.
/// </summary>
public sealed class DbContextMigrationsProvisionerDisposalTests : TestBase
{
    [Fact]
    public async Task should_dispose_owned_service_scope_when_factory_created_context_throws_on_dispose_async()
    {
        // given
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        var scopeTracker = new ScopeDisposalTracker(throwOnDispose: false);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(scopeTracker);
        services.AddScoped<TrackedScopedService>();
        services.AddScoped<IDbContextFactory<ThrowingDisposeDbContext>>(sp => new ScopedDbContextFactory(
            connection,
            sp.GetRequiredService<TrackedScopedService>()
        ));
        services.AddDbContextMigrations<ThrowingDisposeDbContext>();

        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetServices<IResourceProvisioner>().Single();

        // when
        var act = () => provisioner.GetStatusAsync(AbortToken);

        // then
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("context dispose failed");
        scopeTracker.DisposedCount.Should().Be(1);
    }

    [Fact]
    public async Task should_preserve_context_dispose_exception_and_log_when_scope_dispose_also_throws()
    {
        // given
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);

        var scopeTracker = new ScopeDisposalTracker(throwOnDispose: true);
        var logCollector = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(logCollector));
        services.AddSingleton(scopeTracker);
        services.AddScoped<TrackedScopedService>();
        services.AddScoped<IDbContextFactory<ThrowingDisposeDbContext>>(sp => new ScopedDbContextFactory(
            connection,
            sp.GetRequiredService<TrackedScopedService>()
        ));
        services.AddDbContextMigrations<ThrowingDisposeDbContext>();

        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetServices<IResourceProvisioner>().Single();

        // when
        var act = () => provisioner.GetStatusAsync(AbortToken);

        // then: context's disposal exception surfaces, scope still attempted disposal, and scope fault was logged
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("context dispose failed");
        scopeTracker.DisposedCount.Should().Be(1);
        logCollector
            .Entries.Should()
            .ContainSingle(e =>
                string.Equals(e.EventName, "HeadlessDbContextOwnedScopeDisposeFailed", StringComparison.Ordinal)
                && e.Level == LogLevel.Warning
            );
    }

    private sealed class ScopeDisposalTracker(bool throwOnDispose)
    {
        public int DisposedCount { get; private set; }

        public void RecordDispose()
        {
            DisposedCount++;

            if (throwOnDispose)
            {
                throw new InvalidOperationException("scope dispose failed");
            }
        }
    }

    private sealed class TrackedScopedService(ScopeDisposalTracker tracker) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            tracker.RecordDispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ThrowingDisposeDbContext(DbContextOptions<ThrowingDisposeDbContext> options)
        : DbContext(options)
    {
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            throw new InvalidOperationException("context dispose failed");
        }
    }

    private sealed class ScopedDbContextFactory(SqliteConnection connection, TrackedScopedService scoped)
        : IDbContextFactory<ThrowingDisposeDbContext>
    {
        public ThrowingDisposeDbContext CreateDbContext()
        {
            _ = scoped;
            var options = new DbContextOptionsBuilder<ThrowingDisposeDbContext>().UseSqlite(connection).Options;
            return new ThrowingDisposeDbContext(options);
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public List<(LogLevel Level, string? EventName)> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Entries);

        public void Dispose() { }

        private sealed class RecordingLogger(List<(LogLevel Level, string? EventName)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            ) => entries.Add((logLevel, eventId.Name));
        }
    }
}
