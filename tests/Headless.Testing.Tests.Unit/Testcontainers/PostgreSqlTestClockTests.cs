// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Extensions.Time.Testing;
using Npgsql;

namespace Tests.Testcontainers;

public sealed class PostgreSqlTestClockTests : TestBase
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("reader\0")]
    [InlineData("public")]
    // 32 two-byte characters: 64 bytes, one past the limit.
    [InlineData("éééééééééééééééééééééééééééééééé")]
    public async Task should_reject_a_reader_role_that_cannot_name_one_role(string readerRole)
    {
        // Rejected before any connection, so no server is needed.
        var install = () =>
            PostgreSqlTestClock.CreateAsync("Host=localhost", new FakeTimeProvider(), readerRole, AbortToken);

        await install.Should().ThrowAsync<ArgumentException>().WithParameterName(nameof(readerRole));
    }

    [Theory]
    [InlineData(null, "headless_test_clock,pg_catalog,public")]
    [InlineData("app_schema,public", "headless_test_clock,pg_catalog,app_schema,public")]
    [InlineData("PG_CATALOG, app_schema ,\"headless_test_clock\"", "headless_test_clock,pg_catalog,app_schema")]
    [InlineData("\"a,pg_catalog\",\"PG_CATALOG\"", "headless_test_clock,pg_catalog,\"a,pg_catalog\",\"PG_CATALOG\"")]
    [InlineData("\"\"\"pg_catalog\"\"\"", "headless_test_clock,pg_catalog,\"\"\"pg_catalog\"\"\"")]
    public void should_put_the_clock_ahead_of_the_callers_search_path(string? searchPath, string expected)
    {
        var connectionString = new NpgsqlConnectionStringBuilder { Host = "localhost", SearchPath = searchPath };

        var result = PostgreSqlTestClock.WithSearchPath(connectionString.ConnectionString);

        new NpgsqlConnectionStringBuilder(result).SearchPath.Should().Be(expected);
        PostgreSqlTestClock.WithSearchPath(result).Should().Be(result);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(" ")]
    [InlineData("not a connection string")]
    public void should_reject_a_connection_string_it_cannot_read(string? connectionString)
    {
        var rewrite = () => PostgreSqlTestClock.WithSearchPath(connectionString!);

        rewrite.Should().Throw<ArgumentException>();
    }
}
