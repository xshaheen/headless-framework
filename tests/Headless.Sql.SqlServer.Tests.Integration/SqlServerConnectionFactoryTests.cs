using Headless.Sql;
using Headless.Sql.SqlServer;
using Tests.TestSetup;

namespace Tests;

[Collection<SqlServerTestFixture>]
public sealed class SqlServerConnectionFactoryTests(SqlServerTestFixture fixture) : SqlConnectionFactoryTestBase
{
    public override string GetConnection()
    {
        return fixture.ConnectionString;
    }

    public override ISqlConnectionFactory GetFactory()
    {
        return new SqlServerConnectionFactory(GetConnection());
    }

    [Fact]
    public async Task should_execute_sql_command()
    {
        // given
        var sut = GetCurrent();
        var connection = await sut.GetOpenConnectionAsync(AbortToken);
        await using var command = connection.CreateCommand();
        // Drop first so the test does not depend on what an earlier test in the collection left. Mirrors the Postgres
        // sibling's `DROP TABLE IF EXISTS test`.
        command.CommandText = "DROP TABLE IF EXISTS test";
        await command.ExecuteNonQueryAsync(AbortToken);

        command.CommandText = "CREATE TABLE test (id INT PRIMARY KEY, Name NVARCHAR(50))";
        await command.ExecuteNonQueryAsync(AbortToken);

        // when
        command.CommandText = "INSERT INTO test (Id, Name) VALUES (1, 'test')";
        await command.ExecuteNonQueryAsync(AbortToken);

        // then
        command.CommandText = "SELECT COUNT(*) FROM test";
        var result = await command.ExecuteScalarAsync(AbortToken);
        result.Should().Be(1);
    }
}
