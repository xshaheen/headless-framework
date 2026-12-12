// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Context;

/// <summary>
/// The actor a save records in an entity's audit actor ids (<c>CreatedById</c>, <c>UpdatedById</c>,
/// <c>DeletedById</c>, <c>RestoredById</c>).
/// </summary>
/// <param name="UserId">The id recorded on entities whose actor ids are <see cref="Primitives.UserId"/>.</param>
/// <param name="AccountId">The id recorded on entities whose actor ids are <see cref="Primitives.AccountId"/>.</param>
/// <remarks>
/// The recorded actor is who a row is attributed to. It is separate from the acting principal in
/// <see cref="ICurrentUser"/>, which authorization and the audit log read.
/// </remarks>
[PublicAPI]
public readonly record struct StampActor(UserId? UserId, AccountId? AccountId)
{
    /// <summary>Gets the actor that records no id: every actor id the save stamps is left <see langword="null"/>.</summary>
    public static StampActor None => default;
}
