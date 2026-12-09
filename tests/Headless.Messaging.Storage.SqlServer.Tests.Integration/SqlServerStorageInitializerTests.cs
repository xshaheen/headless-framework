// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Dapper;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerTestFixture>]
public sealed class SqlServerStorageInitializerTests(SqlServerTestFixture fixture) : TestBase
{
    [Fact]
    public Task should_create_schema_if_not_exists()
    {
        const string schema = "custom_test_schema";
        return _WithSchemaAsync(
            schema,
            async connection =>
            {
                var schemaExists = await connection.QueryFirstOrDefaultAsync<int>(
                    new CommandDefinition(
                        "SELECT 1 FROM sys.schemas WHERE name = @Schema",
                        new { Schema = schema },
                        cancellationToken: AbortToken
                    )
                );
                schemaExists.Should().Be(1);
            }
        );
    }

    [Theory]
    [InlineData(
        "structure_test",
        "MessagingPublished",
        "Id,Version,Name,Content,Retries,Added,ExpiresAt,StatusName,MessageId"
    )]
    [InlineData(
        "received_test",
        "MessagingReceived",
        "Id,Version,Name,ConsumerIdentity,Content,Retries,Added,ExpiresAt,StatusName,MessageId"
    )]
    public Task should_create_table_with_correct_structure(string schema, string table, string expectedColumns) =>
        _WithSchemaAsync(
            schema,
            async connection =>
            {
                var columns = await connection.QueryAsync<string>(
                    new CommandDefinition(
                        """
                        SELECT COLUMN_NAME FROM INFORMATION_SCHEMA.COLUMNS
                        WHERE TABLE_SCHEMA = @Schema AND TABLE_NAME = @Table
                        """,
                        new { Schema = schema, Table = table },
                        cancellationToken: AbortToken
                    )
                );

                columns.Should().Contain(expectedColumns.Split(','));
            }
        );

    [Fact]
    public Task should_create_indexes_on_published_table() =>
        _WithSchemaAsync(
            "index_test",
            async connection =>
            {
                var indexes = await connection.QueryAsync<string>(
                    new CommandDefinition(
                        """
                        SELECT i.name
                        FROM sys.indexes i
                        INNER JOIN sys.tables t ON i.object_id = t.object_id
                        INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
                        WHERE s.name = @Schema AND t.name = 'MessagingPublished' AND i.name IS NOT NULL
                        """,
                        new { Schema = "index_test" },
                        cancellationToken: AbortToken
                    )
                );

                indexes.Should().HaveCountGreaterThanOrEqualTo(2);
            }
        );

    [Theory]
    [InlineData("MessagingPublished", "IX_MessagingPublished_Version_NextRetryAt")]
    [InlineData("MessagingReceived", "IX_MessagingReceived_Version_NextRetryAt")]
    public Task should_key_retry_pickup_index_on_version_lane_then_next_retry_at(string table, string indexName)
    {
        // Pin every equality predicate before the NextRetryAt range so each lane gets an isolated seek.
        var schema = $"index_shape_test_{Guid.NewGuid():N}";
        return _WithSchemaAsync(
            schema,
            connection => _AssertRetryIndexShapeAsync(connection, schema, table, indexName)
        );
    }

    [Fact]
    public async Task should_serialize_concurrent_fresh_initialization()
    {
        var schema = $"concurrent_init_test_{Guid.NewGuid():N}";

        await Task.WhenAll(
            Enumerable
                .Range(0, 8)
                .Select(_ => TestMessagingSchema.ApplyAsync(fixture.ConnectionString, schema, AbortToken))
        );

        await _WithSchemaAsync(
            schema,
            async connection =>
            {
                await _AssertRetryIndexShapeAsync(
                    connection,
                    schema,
                    "MessagingPublished",
                    "IX_MessagingPublished_Version_NextRetryAt"
                );
                await _AssertRetryIndexShapeAsync(
                    connection,
                    schema,
                    "MessagingReceived",
                    "IX_MessagingReceived_Version_NextRetryAt"
                );
            },
            apply: false
        );
    }

    [Theory]
    [InlineData("MessagingPublished")]
    [InlineData("MessagingReceived")]
    public Task should_create_status_added_composite_index(string table)
    {
        // #508 — the tables step creates the final ([StatusName],[Added]) dashboard index directly.
        const string schema = "status_added_index_test";
        var indexName = $"IX_{table}_StatusName_Added";
        return _WithSchemaAsync(
            schema,
            async connection =>
            {
                var compositeKeyColumns = await _GetIndexColumnsAsync(connection, schema, table, indexName);
                compositeKeyColumns
                    .Should()
                    .BeEquivalentTo(["StatusName", "Added", "Id"], opts => opts.WithStrictOrdering());

                // The dashboard counts filter on IntentType too; carrying it lets them read the index alone.
                var includedColumns = await _GetIndexColumnsAsync(connection, schema, table, indexName, included: true);
                includedColumns.Should().BeEquivalentTo(["IntentType"]);
            }
        );
    }

    [Fact]
    public Task should_be_idempotent() =>
        _WithSchemaAsync(
            "idempotent_test",
            async connection =>
            {
                await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, "idempotent_test", AbortToken);

                var tableCount = await connection.QueryFirstOrDefaultAsync<int>(
                    new CommandDefinition(
                        """
                        SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES
                        WHERE TABLE_SCHEMA = @Schema AND TABLE_NAME IN ('MessagingPublished', 'MessagingReceived')
                        """,
                        new { Schema = "idempotent_test" },
                        cancellationToken: AbortToken
                    )
                );
                tableCount.Should().Be(2);
            }
        );

    [Fact]
    public async Task should_name_constraints_after_the_table_in_every_schema()
    {
        // given - the shared default schema plus a second schema in the same database
        const string otherSchema = "constraint_names";
        await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, "headless", AbortToken);

        await _WithSchemaAsync(
            otherSchema,
            async connection =>
            {
                string[] schemas = ["headless", otherSchema];
                foreach (var schema in schemas)
                {
                    // when - judge only Messaging tables' objects in shared schemas
                    List<string> names =
                    [
                        .. await connection.QueryAsync<string>(
                            new CommandDefinition(
                                """
                                SELECT o.name FROM sys.objects o JOIN sys.tables t ON t.object_id = o.parent_object_id
                                JOIN sys.schemas s ON s.schema_id = t.schema_id
                                WHERE s.name = @Schema AND t.name LIKE 'Messaging%' AND o.type IN ('PK','UQ','F','C','D')
                                UNION ALL
                                SELECT i.name FROM sys.indexes i JOIN sys.tables t ON t.object_id = i.object_id
                                JOIN sys.schemas s ON s.schema_id = t.schema_id
                                WHERE s.name = @Schema AND t.name LIKE 'Messaging%' AND i.name IS NOT NULL
                                """,
                                new { Schema = schema },
                                cancellationToken: AbortToken
                            )
                        ),
                    ];

                    // then
                    names
                        .Should()
                        .Contain([
                            "PK_MessagingReceived",
                            "PK_MessagingPublished",
                            "CK_MessagingReceived_InboxIdentity",
                            "UX_MessagingReceived_InboxRootKey",
                            "FK_MessagingInboxAudit_Operation",
                            "IX_MessagingInboxOperationReceipts_Type_CreatedAt",
                        ]);
                    names.Should().OnlyContain(name => name.Contains("_Messaging", StringComparison.Ordinal));
                    names.Should().NotContain(name => name.Contains($"_{schema}_", StringComparison.Ordinal));
                }
            }
        );
    }

    [Fact]
    public void should_return_correct_table_names()
    {
        const string schema = "table_names";
        var tableNames = TestStorageOptions.TableNames(schema);

        tableNames.GetPublishedTableName().Should().Be($"[{schema}].[MessagingPublished]");
        tableNames.GetReceivedTableName().Should().Be($"[{schema}].[MessagingReceived]");
    }

    [Fact]
    public async Task should_create_nothing_when_cancelled_before_it_starts()
    {
        // given
        const string schema = "cancel_test";
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = () => TestMessagingSchema.ApplyAsync(fixture.ConnectionString, schema, cts.Token);

        // then - the runner honors the token before it opens a connection, so the schema never appears
        await act.Should().ThrowAsync<OperationCanceledException>();
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        var schemaExists = await connection.QueryFirstOrDefaultAsync<int?>(
            new CommandDefinition(
                "SELECT 1 FROM sys.schemas WHERE name = @Schema",
                new { Schema = schema },
                cancellationToken: AbortToken
            )
        );
        schemaExists.Should().BeNull();
    }

    private async Task _WithSchemaAsync(string schema, Func<SqlConnection, Task> verify, bool apply = true)
    {
        if (apply)
        {
            await TestMessagingSchema.ApplyAsync(fixture.ConnectionString, schema, AbortToken);
        }

        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        try
        {
            await verify(connection);
        }
        finally
        {
            await connection.ExecuteAsync(
                new CommandDefinition(TestMessagingSchema.DropSql(schema), cancellationToken: AbortToken)
            );
        }
    }

    private static async Task _AssertRetryIndexShapeAsync(
        SqlConnection connection,
        string schema,
        string table,
        string indexName
    )
    {
        var keyColumns = await _GetIndexColumnsAsync(connection, schema, table, indexName);
        keyColumns.Should().BeEquivalentTo(["Version", "IntentType", "NextRetryAt"], opts => opts.WithStrictOrdering());

        var filter = await connection.QueryFirstOrDefaultAsync<string>(
            new CommandDefinition(
                """
                SELECT i.filter_definition
                FROM sys.indexes i
                INNER JOIN sys.tables t ON i.object_id = t.object_id
                INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
                WHERE s.name = @Schema AND t.name = @Table AND i.name = @IndexName
                """,
                new
                {
                    Schema = schema,
                    Table = table,
                    IndexName = indexName,
                },
                cancellationToken: AbortToken
            )
        );
        filter.Should().Be("([NextRetryAt] IS NOT NULL)");
    }

    private static async Task<List<string>> _GetIndexColumnsAsync(
        SqlConnection connection,
        string schema,
        string table,
        string indexName,
        bool included = false
    ) =>
        [
            .. await connection.QueryAsync<string>(
                new CommandDefinition(
                    """
                    SELECT c.name
                    FROM sys.indexes i
                    INNER JOIN sys.tables t ON i.object_id = t.object_id
                    INNER JOIN sys.schemas s ON t.schema_id = s.schema_id
                    INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                    INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE s.name = @Schema AND t.name = @Table AND i.name = @IndexName AND ic.is_included_column = @Included
                    ORDER BY ic.key_ordinal
                    """,
                    new
                    {
                        Schema = schema,
                        Table = table,
                        IndexName = indexName,
                        Included = included ? 1 : 0,
                    },
                    cancellationToken: AbortToken
                )
            ),
        ];
}
