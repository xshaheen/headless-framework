// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework;

/// <summary>The kind of relational constraint a database save violated.</summary>
[PublicAPI]
public enum ConstraintViolationKind
{
    /// <summary>A primary key, unique constraint, or unique index refused a duplicate value.</summary>
    Unique = 0,

    /// <summary>A foreign key refused an insert, update, or delete that would break referential integrity.</summary>
    Reference = 1,

    /// <summary>A CHECK constraint refused a column value.</summary>
    Check = 2,
}
