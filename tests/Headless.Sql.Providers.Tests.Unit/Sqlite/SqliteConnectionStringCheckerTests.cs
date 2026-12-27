// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Sql.Sqlite;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging;

namespace Tests.Sqlite;

/// <summary>
/// Unit tests for <see cref="SqliteConnectionStringChecker"/>.
/// These are structural tests; integration tests require actual database.
/// </summary>
public sealed class SqliteConnectionStringCheckerTests : TestBase
{
    [Fact]
    public async Task should_return_true_for_in_memory_connection()
    {
        // given
        var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
        var sut = new SqliteConnectionStringChecker(logger);

        // when
        var (connected, databaseExists) = await sut.CheckAsync("Data Source=:memory:", AbortToken);

        // then
        connected.Should().BeTrue();
        databaseExists.Should().BeTrue();
    }

    [Fact]
    public async Task should_return_false_for_invalid_path()
    {
        // given
        var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
        var sut = new SqliteConnectionStringChecker(logger);

        // when
        var (connected, databaseExists) = await sut.CheckAsync(
            "Data Source=/nonexistent/path/that/should/not/exist/db.sqlite;Mode=ReadOnly",
            AbortToken
        );

        // then
        connected.Should().BeFalse();
        databaseExists.Should().BeFalse();
    }

    [Fact]
    public async Task should_log_warning_on_exception()
    {
        // given
        var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
        // Source-generated LoggerMessage gates on IsEnabled before calling Log; default mock returns false.
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var sut = new SqliteConnectionStringChecker(logger);

        // when - use invalid path that will throw
        await sut.CheckAsync("Data Source=/nonexistent/path/that/should/not/exist/db.sqlite;Mode=ReadOnly", AbortToken);

        // then - verify a warning-level Log call was issued.
        // Source-generated LoggerMessage uses a private state struct, so we can't match Log<object>
        // directly via NSubstitute's generic specialization. Inspect raw calls instead.
        logger
            .ReceivedCalls()
            .Should()
            .ContainSingle(call =>
                call.GetMethodInfo().Name == nameof(ILogger.Log)
                && (LogLevel)call.GetArguments()[0]! == LogLevel.Warning
            );
    }

    [Fact]
    public async Task should_report_missing_file_as_not_existing_without_creating_it()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-sqlite-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var missingPath = Path.Combine(tempDir, "missing.db");

        try
        {
            var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
            var sut = new SqliteConnectionStringChecker(logger);

            var result = await sut.CheckAsync($"Data Source={missingPath}", AbortToken);

            result.Connected.Should().BeFalse();
            result.DatabaseExists.Should().BeFalse();
            File.Exists(missingPath).Should().BeFalse("checking a missing database must not create the file");
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task should_report_existing_file_database_as_connected_and_existing()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-sqlite-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "existing.db");

        try
        {
            await using (var init = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
            {
                await init.OpenAsync(AbortToken);
            }

            var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
            var sut = new SqliteConnectionStringChecker(logger);

            var result = await sut.CheckAsync($"Data Source={dbPath}", AbortToken);

            result.Connected.Should().BeTrue();
            result.DatabaseExists.Should().BeTrue();
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
