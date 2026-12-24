// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Encryption;
using Headless.Encryption.PostgreSql;
using Npgsql;

namespace Tests;

[Collection<PostgreSqlEncryptionFixture>]
public sealed class PostgreSqlEncryptionConformanceTests(PostgreSqlEncryptionFixture fixture)
    : EncryptionConformanceTests<PostgreSqlEncryptionFixture>(fixture)
{
    [Theory]
    [InlineData(1, BlindIndexContext.MinLength)]
    [InlineData(0x01_23_45_67, 13)]
    [InlineData(0x7f_ef_ff_fe, 15)]
    [InlineData(int.MaxValue, BlindIndexContext.MaxLength)]
    public async Task should_read_the_lookup_version_from_a_nullable_quoted_text_column(int version, int length)
    {
        var index = new BlindIndex(version, [.. Enumerable.Repeat((byte)0xff, length)]);
        var expression = PostgreSqlBlindIndex.KeyVersionSql("Lookup\"Index");
        await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            SELECT {expression} FROM (VALUES (@stored), (NULL)) AS rows("Lookup""Index")
            ORDER BY 1 NULLS LAST
            """;
        command.Parameters.AddWithValue("stored", index.ToBase64Url());
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        (await reader.ReadAsync(AbortToken)).Should().BeTrue();
        reader.GetInt32(0).Should().Be(version);
        (await reader.ReadAsync(AbortToken)).Should().BeTrue();
        (await reader.IsDBNullAsync(0, AbortToken)).Should().BeTrue();
    }
}
