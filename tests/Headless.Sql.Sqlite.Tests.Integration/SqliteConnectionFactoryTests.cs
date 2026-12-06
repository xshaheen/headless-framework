using Headless.Sql;
using Headless.Sql.Sqlite;

namespace Tests;

public sealed class SqliteConnectionFactoryTests : SqlConnectionFactoryTestBase
{
    public override string GetConnection()
    {
        return "DataSource=:memory:";
    }

    public override ISqlConnectionFactory GetFactory()
    {
        return new SqliteConnectionFactory(GetConnection());
    }

    [Fact]
    public async Task should_execute_sql_command()
    {
        // given
        await using var sut = GetCurrent();
        var connection = await sut.GetOpenConnectionAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "CREATE TABLE test (id INTEGER PRIMARY KEY, name TEXT)";
        await command.ExecuteNonQueryAsync(AbortToken);

        // when
        command.CommandText = "INSERT INTO test (name) VALUES ('test')";
        await command.ExecuteNonQueryAsync(AbortToken);

        // then
        command.CommandText = "SELECT COUNT(*) FROM test";
        var result = await command.ExecuteScalarAsync(AbortToken);
        result.Should().Be(1);
    }
}
