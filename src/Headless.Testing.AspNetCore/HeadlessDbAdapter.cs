// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Respawn;

namespace Headless.Testing.AspNetCore;

/// <summary>
/// Respawn database adapters the framework adds beside the ones <see cref="DbAdapter"/> ships. Assign one to
/// <see cref="DatabaseResetOptions.DbAdapter"/>.
/// </summary>
[PublicAPI]
public static class HeadlessDbAdapter
{
    /// <summary>
    /// A PostgreSQL adapter that truncates only the tables holding rows. Inside the reset's one transaction it locks
    /// every table the reset owns in <c>ACCESS EXCLUSIVE</c> mode, in the order <see cref="DbAdapter.Postgres"/>
    /// truncates them, checks every table for a row in one query, and then runs one
    /// <c>TRUNCATE ... CASCADE</c> over the tables that hold one. The whole reset is one command and one round trip.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A suite whose tests each write a handful of tables pays for those tables only, instead of a truncate of every
    /// table, whose cost grows with the schema. The locks are the ones <see cref="DbAdapter.Postgres"/> takes, so a
    /// reset still waits for every open transaction on a table it owns, and sequences keep counting, as they do under
    /// <see cref="DbAdapter.Postgres"/>.
    /// </para>
    /// <para>
    /// One difference remains: <c>CASCADE</c> empties a preserved table whose foreign key references a reset table
    /// only when that reset table held rows, whereas <see cref="DbAdapter.Postgres"/> empties it on every reset.
    /// The check reads with row-level security off, so a table hidden by a policy fails the reset instead of being
    /// skipped.
    /// </para>
    /// </remarks>
    public static IDbAdapter PostgresDirtyTables { get; } = new PostgresDirtyTablesDbAdapter(useReplicaDelete: false);

    /// <summary>
    /// A PostgreSQL adapter that clears only the tables holding rows using <c>DELETE</c> under
    /// <c>SET LOCAL session_replication_role = replica</c> and <c>SET LOCAL row_security = off</c> inside one
    /// <c>DO</c> block, avoiding <c>ACCESS EXCLUSIVE</c> table locks.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Prefer this over <see cref="PostgresDirtyTables"/> on schemas with active background readers or dispatchers
    /// (such as messaging outbox pollers) where <c>LOCK TABLE ... IN ACCESS EXCLUSIVE MODE</c> adds lock overhead or
    /// causes <c>40P01</c> deadlocks. Empty tables are skipped via <c>IF EXISTS (SELECT 1 FROM ...)</c>, foreign-key
    /// cycles are cleared without disabling triggers per table, preserved tables keep their rows, and identity
    /// sequences keep counting.
    /// </para>
    /// <para>
    /// Requires permission to set <c>session_replication_role</c> (superuser, or a role granted
    /// <c>SET ON PARAMETER session_replication_role</c> on PostgreSQL 15+) and reads with row-level security off, so a
    /// role hidden by a policy fails the reset instead of silently skipping rows. Unlike
    /// <see cref="PostgresDirtyTables"/>, it takes <c>ROW EXCLUSIVE</c> locks only on dirty tables and does not wait
    /// for readers of untouched tables.
    /// </para>
    /// </remarks>
    public static IDbAdapter PostgresDirtyTablesDelete { get; } =
        new PostgresDirtyTablesDbAdapter(useReplicaDelete: true);
}
