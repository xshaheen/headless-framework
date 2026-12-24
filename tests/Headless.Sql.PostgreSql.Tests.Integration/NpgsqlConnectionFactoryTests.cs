using Headless.Sql;
using Headless.Sql.PostgreSql;
using Tests.TestSetup;

namespace Tests;

[Collection<NpgsqlTestFixture>]
public sealed class NpgsqlConnectionFactoryTests(NpgsqlTestFixture fixture) : SqlConnectionFactoryTestBase
{
    public override string GetConnection()
    {
        return fixture.ConnectionString;
    }

    public override ISqlConnectionFactory GetFactory()
    {
        return new NpgsqlConnectionFactory(GetConnection());
    }

    [Fact]
    public async Task should_execute_sql_command()
    {
        // given
        await using var sut = GetCurrent();
        var connection = await sut.GetOpenConnectionAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DROP TABLE IF EXISTS test";
        await command.ExecuteNonQueryAsync(AbortToken);

        command.CommandText = "CREATE TABLE test (id INT PRIMARY KEY, Name TEXT)";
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
