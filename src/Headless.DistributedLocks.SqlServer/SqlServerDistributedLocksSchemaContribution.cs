// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.SqlServer;

namespace Headless.DistributedLocks.SqlServer;

/// <summary>
/// The DistributedLocks feature's schema contribution for SQL Server: the fence sequence that
/// exclusive session acquires draw from in their grant batch, as one idempotent step the Headless schema runner
/// applies.
/// </summary>
internal static class SqlServerDistributedLocksSchemaContribution
{
    public const string StepVersion = "1";

    /// <summary>The quoted, schema-qualified name of the fence sequence for <paramref name="keyPrefix"/>.</summary>
    public static string QualifiedSequence(string schema, string keyPrefix)
    {
        return $"{SqlServerIdentifier.Quote(schema)}.{SqlServerIdentifier.Quote(SqlServerIdentifier.FenceSequenceName(keyPrefix))}";
    }

    public static SchemaContribution Create(
        SqlServerDistributedLockOptions options,
        DistributedLockOptions lockOptions,
        DistributedLocksStorageOptions storageOptions
    )
    {
        var schema = storageOptions.Schema;
        var sequenceName = SqlServerIdentifier.FenceSequenceName(lockOptions.KeyPrefix);
        var qualifiedSequence = QualifiedSequence(schema, lockOptions.KeyPrefix);

        // Both names are safe inside the N'' literals: the schema passed SQL Server's regular-identifier validation at
        // startup, and the sequence name keeps only [A-Za-z0-9_].
        var sql = $"""
            IF NOT EXISTS (
                SELECT 1
                FROM sys.sequences s
                JOIN sys.schemas sc ON sc.schema_id = s.schema_id
                WHERE s.name = N'{sequenceName}' AND sc.name = N'{schema}'
            )
                CREATE SEQUENCE {qualifiedSequence} AS bigint START WITH 1 INCREMENT BY 1 NO CYCLE;
            """;

        return new SchemaContribution(
            // Each key prefix owns its own sequence, so hosts with different prefixes in one schema must keep separate
            // history rows; under one identity the second host would never create its sequence.
            feature: SchemaContribution.FeatureId(
                "DistributedLocks",
                (sequenceName, SqlServerIdentifier.FenceSequenceName(DistributedLockOptions.DefaultKeyPrefix))
            ),
            dialect: SqlServerSchemaDialect.Instance,
            createConnection: options.CreateConnection,
            schema: schema,
            steps: [new SchemaStep(StepVersion, "Create the fence sequence.", sql)],
            // Without fencing nothing reads the sequence, so the host does not verify it; the deploy script and
            // 'resources provision' still create it, which costs one unused sequence.
            exportOnly: !options.EnableFencing,
            objects: [SchemaObject.Sequence(sequenceName)]
        );
    }
}
