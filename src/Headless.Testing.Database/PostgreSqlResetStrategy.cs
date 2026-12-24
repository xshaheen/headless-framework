// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Testing.Database;

/// <summary>
/// The reset strategy used on PostgreSQL databases.
/// </summary>
[PublicAPI]
public enum PostgreSqlResetStrategy
{
    /// <summary>
    /// Probes for dirty tables with <c>SET LOCAL row_security = off</c> and deletes only dirty tables under
    /// <c>SET LOCAL session_replication_role = replica</c> in one round trip. Avoids <c>ACCESS EXCLUSIVE</c> table
    /// locks, does not block concurrent readers or background pollers, clears foreign-key cycles without disabling
    /// triggers per table, and never cascades into preserved tables. Requires permission to set
    /// <c>session_replication_role</c> (superuser, or <c>GRANT SET ON PARAMETER session_replication_role</c> on
    /// PostgreSQL 15+).
    /// </summary>
    ReplicaDelete = 0,

    /// <summary>
    /// Locks every owned table in <c>ACCESS EXCLUSIVE</c> mode, probes for dirty tables with
    /// <c>SET LOCAL row_security = off</c>, and runs one <c>TRUNCATE TABLE ... CASCADE</c> over the dirty tables in
    /// one round trip. Works without <c>session_replication_role</c> privilege. Note that <c>CASCADE</c> also empties
    /// any preserved or filtered-out table (including tables in sibling schemas) whose foreign key references a dirty
    /// reset table.
    /// </summary>
    DirtyTruncate = 1,

    /// <summary>
    /// Deletes only dirty tables in foreign-key topological order with <c>SET LOCAL row_security = off</c>, without
    /// setting <c>session_replication_role</c> or taking <c>ACCESS EXCLUSIVE</c> table locks. Works for roles without
    /// <c>session_replication_role</c> privilege on acyclic schemas; throws <see cref="InvalidOperationException"/> at
    /// <see cref="DatabaseReset.CreateAsync(System.Data.Common.DbConnection, DatabaseResetOptions?, CancellationToken)"/>
    /// if the resettable tables contain a foreign-key cycle. Because foreign-key triggers remain enabled, an
    /// <c>ON DELETE CASCADE</c> or <c>ON DELETE SET NULL</c> foreign key from a preserved or filtered-out table to a
    /// dirty reset table still fires.
    /// </summary>
    OrderedDelete = 2,
}
