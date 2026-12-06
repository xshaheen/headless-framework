// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Headless.EntityFramework;

/// <summary>
/// Describes a relational constraint violation reported by a failed <c>SaveChanges</c> call: the database constraint
/// name, whether it was a unique or foreign-key violation, and the tracked <see cref="EntityEntry" /> instances that
/// participated in the failed save.
/// </summary>
/// <param name="ConstraintName">
/// The violated key, unique index, or foreign key as the database names it (for an EF index, its
/// <c>GetDatabaseName()</c>; for a foreign key, its <c>GetConstraintName()</c>).
/// </param>
/// <param name="Kind">Whether the violated constraint is a unique constraint/index or a foreign key.</param>
/// <param name="Entries">
/// The tracked entries reported by <see cref="Microsoft.EntityFrameworkCore.DbUpdateException.Entries" />, or empty
/// when the provider surfaced the fault outside a <see cref="Microsoft.EntityFrameworkCore.DbUpdateException" />.
/// </param>
[PublicAPI]
public sealed record ConstraintViolation(
    string ConstraintName,
    ConstraintViolationKind Kind,
    IReadOnlyList<EntityEntry> Entries
);
