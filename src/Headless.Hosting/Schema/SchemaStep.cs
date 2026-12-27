// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Checks;

namespace Headless.Hosting.Schema;

/// <summary>
/// One idempotent DDL step a feature contributes to the Headless schema runner. The runner applies a step at most
/// once per schema, records it in the history table with a checksum of its SQL, and never re-runs a recorded step.
/// </summary>
/// <remarks>
/// A step's SQL must be idempotent (<c>IF NOT EXISTS</c> on every create, catalog checks around every alter): the
/// runner re-runs a step once after absorbing a concurrent-DDL race, and the exported deploy script is safe to run
/// twice only because every step is. A step must not create the schema; the runner creates it with the history table.
/// </remarks>
public sealed record SchemaStep
{
    /// <summary>Creates a step.</summary>
    /// <param name="version">
    /// The step's version, unique within its feature. Never renumber or edit a shipped step: add a new version, because
    /// the recorded checksum pins the applied SQL.
    /// </param>
    /// <param name="description">A human-readable summary recorded in the history table.</param>
    /// <param name="sql">The idempotent DDL batch.</param>
    /// <param name="supersededChecksums">
    /// The checksums (<see cref="SchemaRunnerChecksum.ForSql"/>) of other texts of this step that a release shipped,
    /// for a step that was edited after it shipped and then restored to its first released text. A history row that
    /// records one of them verifies as this step, because the database ran a released text of it; the runner never
    /// re-runs it. Repair the objects such a text created with a new step. Omit for a step that shipped one text.
    /// </param>
    /// <exception cref="ArgumentException">
    /// <paramref name="version"/>, <paramref name="description"/>, or <paramref name="sql"/> is null, empty, or
    /// whitespace, or <paramref name="supersededChecksums"/> holds a null or whitespace checksum.
    /// </exception>
    public SchemaStep(string version, string description, string sql, IReadOnlyList<string>? supersededChecksums = null)
    {
        Version = Argument.IsNotNullOrWhiteSpace(version);
        Description = Argument.IsNotNullOrWhiteSpace(description);
        Sql = Argument.IsNotNullOrWhiteSpace(sql);
        SupersededChecksums = supersededChecksums ?? [];
        Argument.IsTrue(
            SupersededChecksums.All(static checksum => !string.IsNullOrWhiteSpace(checksum)),
            "A superseded checksum cannot be null or whitespace.",
            nameof(supersededChecksums)
        );
    }

    /// <summary>The step's version, unique within its feature.</summary>
    public string Version { get; }

    /// <summary>The step's description, recorded in the history table.</summary>
    public string Description { get; }

    /// <summary>The idempotent DDL batch.</summary>
    public string Sql { get; }

    /// <summary>
    /// The checksums of other released texts of this step that a history row may record and still verify as this
    /// step. Empty for a step that shipped one text.
    /// </summary>
    public IReadOnlyList<string> SupersededChecksums { get; }
}

/// <summary>
/// The ordered steps one feature contributes to one schema in one database, plus how to reach that database. The
/// runner groups contributions by database, so every feature sharing a connection is applied under one lock in one
/// pass.
/// </summary>
public sealed record SchemaContribution
{
    /// <summary>Creates a contribution.</summary>
    /// <param name="feature">
    /// The feature's stable name (<c>"Sequences"</c>), recorded in the history table. Renaming it orphans its history.
    /// </param>
    /// <param name="dialect">The database dialect that owns locking, history DDL, and error classification.</param>
    /// <param name="createConnection">
    /// Creates an unopened connection to the feature's database. The runner derives the database identity from it
    /// before opening, opens it, and disposes it.
    /// </param>
    /// <param name="schema">The already-validated schema that holds the feature's objects and the history table.</param>
    /// <param name="steps">The feature's steps, applied in list order.</param>
    /// <param name="exportOnly">
    /// <see langword="true"/> limits the contribution to <see cref="SchemaRunner.ExportScript"/>: the runner neither
    /// applies nor verifies it. For a feature that runs its database's steps with a runner of its own, so that one
    /// database being unreachable cannot fail the host's startup, and still belongs in the host's deploy script.
    /// </param>
    /// <param name="hostStateTables">
    /// The unquoted names, within <paramref name="schema"/>, of the feature's tables whose rows are host state rather
    /// than application data: rows the feature writes at startup from code (definitions) or keeps live while the host
    /// runs (cluster membership). A tool that clears application data between tests must keep them, because the
    /// running host never writes them again. Omit for a feature whose tables hold only application data.
    /// </param>
    /// <param name="objects">
    /// The tables and sequences the steps create, in creation order: <c>resources purge</c> deletes the tables' rows
    /// and <c>resources delete</c> drops the objects, both in reverse order so a foreign key never blocks them. Names
    /// come from the same options as the steps, so a configured name is honored. Omit only for a contribution that
    /// cannot be cleared or torn down; those operations then report it as unsupported.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="dialect"/>, <paramref name="createConnection"/>, or <paramref name="steps"/> is null.</exception>
    /// <exception cref="ArgumentException">
    /// <paramref name="feature"/> or <paramref name="schema"/> is null or whitespace, <paramref name="steps"/> is
    /// empty, two steps share a version, or <paramref name="hostStateTables"/> holds a null or whitespace name.
    /// </exception>
    public SchemaContribution(
        string feature,
        ISchemaDialect dialect,
        Func<DbConnection> createConnection,
        string schema,
        IReadOnlyList<SchemaStep> steps,
        bool exportOnly = false,
        IReadOnlyList<string>? hostStateTables = null,
        IReadOnlyList<SchemaObject>? objects = null
    )
    {
        Feature = Argument.IsNotNullOrWhiteSpace(feature);
        Dialect = Argument.IsNotNull(dialect);
        CreateConnection = Argument.IsNotNull(createConnection);
        Schema = Argument.IsNotNullOrWhiteSpace(schema);
        Argument.IsNotNull(steps);
        Argument.IsTrue(steps.Count > 0, "A schema contribution needs at least one step.", nameof(steps));
        Argument.HasNoDuplicates(
            steps.Select(s => s.Version).ToList(),
            StringComparer.Ordinal,
            "A schema contribution cannot repeat a step version.",
            nameof(steps)
        );
        Steps = steps;
        ExportOnly = exportOnly;
        HostStateTables = hostStateTables ?? [];
        Objects = objects ?? [];
        Argument.IsTrue(Objects.All(static o => o is not null), "A schema object cannot be null.", nameof(objects));
        Argument.IsTrue(
            HostStateTables.All(static name => !string.IsNullOrWhiteSpace(name)),
            "A host-state table name cannot be null or whitespace.",
            nameof(hostStateTables)
        );
    }

    /// <summary>The feature's stable name.</summary>
    public string Feature { get; }

    /// <summary>The database dialect.</summary>
    public ISchemaDialect Dialect { get; }

    /// <summary>Creates an unopened connection to the feature's database.</summary>
    public Func<DbConnection> CreateConnection { get; }

    /// <summary>The schema that holds the feature's objects and the history table.</summary>
    public string Schema { get; }

    /// <summary>The feature's steps, in application order.</summary>
    public IReadOnlyList<SchemaStep> Steps { get; }

    /// <summary>Whether the runner only exports the steps, and never applies or verifies them.</summary>
    public bool ExportOnly { get; }

    /// <summary>
    /// The unquoted names, within <see cref="Schema"/>, of the tables whose rows are host state written at startup or
    /// kept live by the running host, so a test data reset keeps them. Empty when every table holds application data.
    /// </summary>
    public IReadOnlyList<string> HostStateTables { get; }

    /// <summary>
    /// The tables and sequences the steps create, listed in creation order: clear deletes the tables' rows and teardown
    /// drops the objects in reverse of that order, so a table is always handled before the tables its foreign keys
    /// reference. A list out of creation order can fail clear or teardown on a foreign key. Empty when the contribution
    /// declares none.
    /// </summary>
    public IReadOnlyList<SchemaObject> Objects { get; }

    /// <summary>
    /// Returns the identity of the database the contribution reaches, read from an unopened connection, so contributions
    /// that each build their own connection to one database share one lock and one pass.
    /// </summary>
    internal async ValueTask<string> GetDatabaseIdentityAsync()
    {
        var probe = CreateConnection();

        await using (probe.ConfigureAwait(false))
        {
            return Dialect.DatabaseIdentity(probe);
        }
    }

    /// <summary>
    /// Returns the history identity of a feature whose object names are configurable: <paramref name="feature"/>
    /// alone when every name is its default, otherwise the feature followed by positional colon-separated slots up to
    /// the last non-default name (<c>Sequences:counters</c>, or <c>Encryption::custom</c> when only the second slot
    /// differs from its default).
    /// </summary>
    /// <remarks>
    /// Two hosts that share a schema but name the feature's objects differently create different objects with
    /// different SQL. Under one identity the second host would read the first host's row as a checksum change and never
    /// create its own objects; the positional names in the identity keep their histories apart even when two hosts
    /// customize different table slots to the same name.
    /// </remarks>
    /// <param name="feature">The feature's stable name.</param>
    /// <param name="names">Each configurable name as (configured, default); a null configured name means the default.</param>
    /// <returns>The history identity.</returns>
    /// <exception cref="ArgumentException"><paramref name="feature"/> is null or whitespace.</exception>
    public static string FeatureId(string feature, params ReadOnlySpan<(string? Configured, string Default)> names)
    {
        Argument.IsNotNullOrWhiteSpace(feature);

        var lastChanged = -1;

        for (var i = 0; i < names.Length; i++)
        {
            var (configured, @default) = names[i];

            if (configured is not null && !string.Equals(configured, @default, StringComparison.Ordinal))
            {
                lastChanged = i;
            }
        }

        if (lastChanged < 0)
        {
            return feature;
        }

        var id = new System.Text.StringBuilder(feature);

        for (var i = 0; i <= lastChanged; i++)
        {
            var (configured, @default) = names[i];
            id.Append(':');

            if (configured is not null && !string.Equals(configured, @default, StringComparison.Ordinal))
            {
                id.Append(configured);
            }
        }

        return id.ToString();
    }
}
