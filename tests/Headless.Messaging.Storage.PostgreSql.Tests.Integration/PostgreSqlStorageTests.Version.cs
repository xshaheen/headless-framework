// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Npgsql;

namespace Tests;

public partial class PostgreSqlStorageTests
{
    // The statements the release notes give an application that chose its own version, character for character.
    private const string _VersionUpgradeStatements = """
        UPDATE "headless"."messaging_published" SET "version" = 'v1' WHERE "version" = '<old version>';
        UPDATE "headless"."messaging_received" SET "version" = 'v1' WHERE "version" = '<old version>';
        """;

    [Fact]
    public override Task should_store_rows_under_v1_and_pick_them_up()
    {
        return base.should_store_rows_under_v1_and_pick_them_up();
    }

    [Fact]
    public override Task should_leave_rows_of_another_stored_version_until_the_upgrade_statements_run()
    {
        return base.should_leave_rows_of_another_stored_version_until_the_upgrade_statements_run();
    }

    [Fact]
    public override Task should_not_block_a_keyed_row_behind_an_earlier_row_of_another_version()
    {
        return base.should_not_block_a_keyed_row_behind_an_earlier_row_of_another_version();
    }

    [Fact]
    public Task should_park_the_key_of_a_row_the_retry_pickup_cannot_read()
    {
        return VerifyPoisonRowParksItsKeyAsync();
    }

    protected override async Task<string?> GetStoredVersionAsync(Guid storageId, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);

        return await connection.ExecuteScalarAsync<string?>(
            new CommandDefinition(
                """
                SELECT "version" FROM headless.messaging_published WHERE "id"=@Id
                UNION ALL
                SELECT "version" FROM headless.messaging_received WHERE "id"=@Id;
                """,
                new { Id = storageId },
                cancellationToken: cancellationToken
            )
        );
    }

    protected override async Task SetStoredVersionAsync(
        Guid storageId,
        string version,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                """
                UPDATE headless.messaging_published SET "version"=@Version WHERE "id"=@Id;
                UPDATE headless.messaging_received SET "version"=@Version WHERE "id"=@Id;
                """,
                new { Id = storageId, Version = version },
                cancellationToken: cancellationToken
            )
        );
    }

    protected override async Task RunVersionUpgradeStatementsAsync(
        string oldVersion,
        CancellationToken cancellationToken
    )
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.ExecuteAsync(
            new CommandDefinition(
                _VersionUpgradeStatements.Replace("<old version>", oldVersion, StringComparison.Ordinal),
                cancellationToken: cancellationToken
            )
        );
    }
}
