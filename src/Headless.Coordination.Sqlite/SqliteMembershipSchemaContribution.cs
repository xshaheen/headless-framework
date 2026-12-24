// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting.Schema;
using Headless.Sql.Sqlite;

namespace Headless.Coordination.Sqlite;

/// <summary>
/// The Coordination feature's schema contribution for SQLite: the membership generation, descriptor, and liveness
/// tables plus the liveness index, as idempotent steps the Headless schema runner applies.
/// </summary>
internal static class SqliteMembershipSchemaContribution
{
    public const string TablesStepVersion = "1";
    public const string DutyAgesStepVersion = "2";

    public static SchemaContribution Create(
        SqliteCoordinationOptions providerOptions,
        CoordinationStorageOptions storageOptions
    )
    {
        var dialect = SqliteDialect.Instance;
        var schema = storageOptions.Schema;
        var t = new CoordinationTables(dialect, schema);
        const string emptyJson = "'{}'";
        string pk(string table) => dialect.Quote("pk_" + table);

        // TEXT compares with SQLite's BINARY collation, so cluster names and node ids match ordinally, as PostgreSQL's
        // "C" and SQL Server's _BIN2 key columns do. Instants are the dialect's fixed-width UTC text, and JSON is text.
        // Index names are global to a SQLite file, so the index carries the schema prefix like the tables.
        var tablesSql = $"""
            CREATE TABLE IF NOT EXISTS {t.Generation} (
                {t.ClusterName} TEXT NOT NULL,
                {t.NodeId} TEXT NOT NULL,
                {t.CurrentIncarnation} INTEGER NOT NULL,
                {t.UpdatedAt} TEXT NOT NULL,
                CONSTRAINT {pk(t.GenerationTableName)} PRIMARY KEY ({t.ClusterName}, {t.NodeId})
            );

            CREATE TABLE IF NOT EXISTS {t.Descriptor} (
                {t.ClusterName} TEXT NOT NULL,
                {t.NodeId} TEXT NOT NULL,
                {t.Incarnation} INTEGER NOT NULL,
                {t.HostName} TEXT NULL,
                {t.Endpoints} TEXT NOT NULL DEFAULT {emptyJson},
                {t.Role} TEXT NULL,
                {t.Metadata} TEXT NOT NULL DEFAULT {emptyJson},
                {t.CreatedAt} TEXT NOT NULL,
                CONSTRAINT {pk(t.DescriptorTableName)} PRIMARY KEY ({t.ClusterName}, {t.NodeId}, {t.Incarnation})
            );

            CREATE TABLE IF NOT EXISTS {t.Liveness} (
                {t.ClusterName} TEXT NOT NULL,
                {t.NodeId} TEXT NOT NULL,
                {t.Incarnation} INTEGER NOT NULL,
                {t.LastBeat} TEXT NOT NULL,
                {t.LeftAt} TEXT NULL,
                CONSTRAINT {pk(t.LivenessTableName)} PRIMARY KEY ({t.ClusterName}, {t.NodeId}, {t.Incarnation})
            );

            CREATE INDEX IF NOT EXISTS {dialect.Quote(
                SqliteDialect.QualifiedName(schema, "ix_" + t.LivenessTableName + "_cluster_lastbeat")
            )}
                ON {t.Liveness} ({t.ClusterName}, {t.LastBeat});
            """;

        // Added after the tables step shipped. SQLite has no ADD COLUMN IF NOT EXISTS and no procedural guard, so the
        // step rebuilds the liveness table with the column instead: the runner applies a step in one transaction and
        // SQLite's DDL is transactional, so the rebuild is atomic, and running it again only rebuilds the table again.
        // The duty ages are rewritten by the next heartbeat, so the copy leaves them out.
        var rebuilt = SqliteDialect.QualifiedName(schema, t.LivenessTableName + "_rebuild");
        var copied = $"{t.ClusterName}, {t.NodeId}, {t.Incarnation}, {t.LastBeat}, {t.LeftAt}";
        var dutyAgesSql = $"""
            DROP TABLE IF EXISTS {dialect.Quote(rebuilt)};

            CREATE TABLE {dialect.Quote(rebuilt)} (
                {t.ClusterName} TEXT NOT NULL,
                {t.NodeId} TEXT NOT NULL,
                {t.Incarnation} INTEGER NOT NULL,
                {t.LastBeat} TEXT NOT NULL,
                {t.LeftAt} TEXT NULL,
                {t.DutyAges} TEXT NULL,
                CONSTRAINT {pk(t.LivenessTableName)} PRIMARY KEY ({t.ClusterName}, {t.NodeId}, {t.Incarnation})
            );

            INSERT INTO {dialect.Quote(rebuilt)} ({copied})
            SELECT {copied} FROM {t.Liveness};

            DROP TABLE {t.Liveness};

            ALTER TABLE {dialect.Quote(rebuilt)} RENAME TO {t.Liveness};

            CREATE INDEX IF NOT EXISTS {dialect.Quote(
                SqliteDialect.QualifiedName(schema, "ix_" + t.LivenessTableName + "_cluster_lastbeat")
            )}
                ON {t.Liveness} ({t.ClusterName}, {t.LastBeat});
            """;

        return new SchemaContribution(
            feature: "Coordination",
            dialect: SqliteSchemaDialect.Instance,
            createConnection: () => dialect.CreateConnection(providerOptions.ConnectionString),
            schema: schema,
            steps:
            [
                new SchemaStep(
                    TablesStepVersion,
                    "Create the membership generation, descriptor, and liveness tables.",
                    tablesSql
                ),
                new SchemaStep(
                    DutyAgesStepVersion,
                    "Add the duty-age column the heartbeat publishes to the liveness table.",
                    dutyAgesSql
                ),
            ],
            // SQLite has no schemas: the schema is a prefix of each table's name, so the stored table is named with it.
            hostStateTables:
            [
                SqliteDialect.QualifiedName(schema, t.GenerationTableName),
                SqliteDialect.QualifiedName(schema, t.DescriptorTableName),
                SqliteDialect.QualifiedName(schema, t.LivenessTableName),
            ],
            objects:
            [
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, t.GenerationTableName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, t.DescriptorTableName)),
                SchemaObject.Table(SqliteDialect.QualifiedName(schema, t.LivenessTableName)),
            ]
        );
    }
}
