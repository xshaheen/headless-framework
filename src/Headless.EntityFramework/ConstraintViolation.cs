// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.EntityFramework;

/// <summary>
/// Describes a relational constraint violation reported by a failed <c>SaveChanges</c> call: the database constraint
/// name when the engine reported one, whether it was a unique, foreign-key, CHECK, or exclusion violation, and the
/// tracked <see cref="EntityEntry" /> instances that participated in the failed save.
/// </summary>
/// <param name="ConstraintName">
/// The violated key, unique index, foreign key, CHECK constraint, or exclusion constraint as the database names it (for
/// an EF index, its <c>GetDatabaseName()</c>; for a foreign key or CHECK constraint, its <c>GetConstraintName()</c>; for
/// an exclusion constraint, the name its DDL declares), or <see langword="null" /> when the engine did not report a
/// constraint name.
/// </param>
/// <param name="Kind">
/// Whether the violated constraint is a unique constraint/index, foreign key, CHECK constraint, or PostgreSQL exclusion
/// constraint.
/// </param>
/// <param name="Entries">
/// The tracked entries reported by <see cref="Microsoft.EntityFrameworkCore.DbUpdateException.Entries" />, or empty
/// when the provider surfaced the fault outside a <see cref="Microsoft.EntityFrameworkCore.DbUpdateException" />.
/// </param>
[PublicAPI]
public sealed record ConstraintViolation(
    string? ConstraintName,
    ConstraintViolationKind Kind,
    IReadOnlyList<EntityEntry> Entries
);
