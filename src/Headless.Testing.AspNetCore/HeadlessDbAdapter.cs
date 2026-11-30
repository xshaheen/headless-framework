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
    public static IDbAdapter PostgresDirtyTables { get; } = new PostgresDirtyTablesDbAdapter();
}
