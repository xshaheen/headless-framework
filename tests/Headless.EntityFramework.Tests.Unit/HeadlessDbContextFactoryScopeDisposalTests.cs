// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.EntityFramework;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public sealed class HeadlessDbContextFactoryScopeDisposalTests : TestBase
{
    [Fact]
    public void should_rethrow_primary_exception_and_log_when_sync_cleanup_scope_dispose_throws()
    {
        // given — scoped service throws on sync Dispose() (e.g. async-only disposable) and context ctor throws
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        var logCollector = new LogCollector();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logCollector));
        services.AddScoped<AsyncOnlyScopedService>();
        services.AddHeadlessDbContext<SyncThrowingContext>(options => options.UseSqlite(connection));

        using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<SyncThrowingContext>>();

        // when
        var act = () => factory.CreateDbContext();

        // then — primary constructor exception wins; disposal failure is logged under OwnedScopeDisposeFailed
        act.Should().Throw<InvalidOperationException>().WithMessage("primary sync ctor failure");
        logCollector
            .Entries.Should()
            .ContainSingle(e =>
                e.EventName == "HeadlessDbContextOwnedScopeDisposeFailed" && e.Level == LogLevel.Warning
            )
            .Which.Exception.Should()
            .BeOfType<InvalidOperationException>()
            .Which.Message.Should()
            .Contain("IAsyncDisposable");
    }

    [Fact]
    public async Task should_rethrow_primary_exception_and_log_when_async_cleanup_scope_dispose_throws()
    {
        // given — scoped service throws on DisposeAsync() and context ctor throws
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var logCollector = new LogCollector();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logCollector));
        services.AddScoped<FaultingAsyncDisposableService>();
        services.AddHeadlessDbContext<AsyncThrowingContext>(options => options.UseSqlite(connection));

        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<AsyncThrowingContext>>();

        // when
        var act = () => factory.CreateDbContextAsync(AbortToken);

        // then — primary constructor exception wins; disposal failure is logged under OwnedScopeDisposeFailed
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("primary async ctor failure");
        logCollector
            .Entries.Should()
            .ContainSingle(e =>
                e.EventName == "HeadlessDbContextOwnedScopeDisposeFailed" && e.Level == LogLevel.Warning
            )
            .Which.Exception.Should()
            .BeOfType<IOException>()
            .Which.Message.Should()
            .Be("secondary dispose failure");
    }

    [Fact]
    public async Task should_rethrow_primary_exception_and_log_when_migrations_provisioner_cleanup_scope_dispose_throws()
    {
        // given — migrations provisioner opens a scope to resolve the context; both ctor and scope disposal throw
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync(AbortToken);
        var logCollector = new LogCollector();

        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(logCollector));
        services.AddScoped<FaultingAsyncDisposableService>();
        services.AddHeadlessDbContext<AsyncThrowingContext>(options => options.UseSqlite(connection));
        services.AddDbContextMigrations<AsyncThrowingContext>();

        await using var provider = services.BuildServiceProvider();
        var provisioner = provider.GetRequiredService<IResourceProvisioner>();

        // when
        var act = () => provisioner.VerifyAsync(AbortToken);

        // then — primary constructor exception wins; disposal failure is logged under HeadlessDbContextOwnedScopeDisposeFailed
        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("primary async ctor failure");
        logCollector
            .Entries.Should()
            .ContainSingle(e =>
                e.EventName == "HeadlessDbContextOwnedScopeDisposeFailed" && e.Level == LogLevel.Warning
            )
            .Which.Exception.Should()
            .BeOfType<IOException>()
            .Which.Message.Should()
            .Be("secondary dispose failure");
    }

    private sealed class AsyncOnlyScopedService : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FaultingAsyncDisposableService : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => ValueTask.FromException(new IOException("secondary dispose failure"));
    }

    private sealed class SyncThrowingContext : HeadlessDbContext
    {
        public SyncThrowingContext(DbContextOptions<SyncThrowingContext> options, AsyncOnlyScopedService dependency)
            : base(options)
        {
            _ = dependency;
            throw new InvalidOperationException("primary sync ctor failure");
        }

        public override string DefaultSchema => "";
    }

    private sealed class AsyncThrowingContext : HeadlessDbContext
    {
        public AsyncThrowingContext(
            DbContextOptions<AsyncThrowingContext> options,
            FaultingAsyncDisposableService dependency
        )
            : base(options)
        {
            _ = dependency;
            throw new InvalidOperationException("primary async ctor failure");
        }

        public override string DefaultSchema => "";
    }

    private sealed record CapturedLog(LogLevel Level, string? EventName, Exception? Exception);

    private sealed class LogCollector : ILoggerProvider
    {
        public List<CapturedLog> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CollectorLogger(Entries);

        public void Dispose() { }

        private sealed class CollectorLogger(List<CapturedLog> entries) : ILogger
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
            )
            {
                entries.Add(new(logLevel, eventId.Name, exception));
            }
        }
    }
}
