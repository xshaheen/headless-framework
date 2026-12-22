// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Serializer;

/// <summary>How EF Core stores the application's enum columns on a host that sets an <see cref="EnumNaming"/>.</summary>
/// <remarks>
/// The registration asks for the choice because it depends on the database: rows written under one spelling are neither matched by
/// a filter nor readable under the other.
/// </remarks>
[PublicAPI]
#pragma warning disable CA1008 // The registration has to choose, so a zero member would let an unset value pass as a choice.
public enum EnumStorageNaming
{
    /// <summary>
    /// Columns keep the C# member name (<c>InProgress</c>), and an enum collection its numbers, as without a naming.
    /// Choose it for a database that already holds rows and is not being rewritten.
    /// </summary>
    MemberName = 1,

    /// <summary>
    /// Columns hold the same spelling as JSON (<c>in_progress</c>). Choose it for a new database, or after updating the
    /// existing rows and the filters, defaults, and check constraints that name a value.
    /// </summary>
    SamePolicy = 2,
}
#pragma warning restore CA1008
