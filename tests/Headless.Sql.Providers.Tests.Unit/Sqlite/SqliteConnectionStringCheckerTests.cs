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

    [Fact]
    public async Task should_downgrade_uri_mode_rwc_for_existing_and_missing_files()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-sqlite-uri-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var existingPath = Path.Combine(tempDir, "existing.db");
        var missingPath = Path.Combine(tempDir, "missing.db");

        try
        {
            await using (var init = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={existingPath}"))
            {
                await init.OpenAsync(AbortToken);
            }

            var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
            var sut = new SqliteConnectionStringChecker(logger);

            var existingResult = await sut.CheckAsync($"Data Source=file:{existingPath}?mode=rwc", AbortToken);
            var missingResult = await sut.CheckAsync($"Data Source=file:{missingPath}?mode=rwc", AbortToken);

            existingResult.Connected.Should().BeTrue();
            existingResult.DatabaseExists.Should().BeTrue();

            missingResult.Connected.Should().BeFalse();
            missingResult.DatabaseExists.Should().BeFalse();
            File.Exists(missingPath).Should().BeFalse("probing a missing URI file with mode=rwc must not create it");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task should_preserve_in_memory_uris_and_not_create_plain_file_named_mode_memory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-sqlite-mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var deceptivePath = Path.Combine(tempDir, "mode=memory.db");

        try
        {
            var logger = Substitute.For<ILogger<SqliteConnectionStringChecker>>();
            var sut = new SqliteConnectionStringChecker(logger);

            var uriMemory = await sut.CheckAsync(
                $"Data Source=file:mem-{Guid.NewGuid():N}?mode=memory&cache=shared",
                AbortToken
            );
            var uriColonMemory = await sut.CheckAsync("Data Source=file::memory:?cache=shared", AbortToken);
            var plainFile = await sut.CheckAsync($"Data Source={deceptivePath}", AbortToken);

            uriMemory.Connected.Should().BeTrue();
            uriMemory.DatabaseExists.Should().BeTrue();

            uriColonMemory.Connected.Should().BeTrue();
            uriColonMemory.DatabaseExists.Should().BeTrue();

            plainFile.Connected.Should().BeFalse();
            plainFile.DatabaseExists.Should().BeFalse();
            File.Exists(deceptivePath)
                .Should()
                .BeFalse("a regular file path containing 'mode=memory' must not be created");
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            Directory.Delete(tempDir, recursive: true);
        }
    }
}
