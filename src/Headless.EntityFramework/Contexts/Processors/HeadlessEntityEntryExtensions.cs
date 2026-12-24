// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Context;
using Headless.Domain;
using Headless.EntityFramework;
using AccountId = Headless.Primitives.AccountId;
using UserId = Headless.Primitives.UserId;

namespace Microsoft.EntityFrameworkCore.ChangeTracking;

/// <summary>
/// Extension methods for <see cref="EntityEntry"/> that set the actor the save pipeline records on one entity, in
/// place of <see cref="ICurrentStampActor.Actor"/>.
/// </summary>
[PublicAPI]
public static class HeadlessEntityEntryExtensions
{
    /// <summary>
    /// Records <paramref name="actor"/> in every audit actor id the next successful save stamps on the entry's entity:
    /// <c>CreatedById</c> on insert, <c>UpdatedById</c> on update, and <c>DeletedById</c> or <c>RestoredById</c> on a
    /// soft delete or restore.
    /// </summary>
    /// <typeparam name="TEntry">The entry type, kept so the call chains after <c>DbSet&lt;T&gt;.Add</c>.</typeparam>
    /// <param name="entry">
    /// The entry of an entity that implements <c>ICreateAudit&lt;TId&gt;</c>, <c>IUpdateAudit&lt;TId&gt;</c>, or
    /// <c>IDeleteAudit&lt;TId&gt;</c> with <c>UserId</c> or <c>AccountId</c>.
    /// </param>
    /// <param name="actor">
    /// The actor to record. <see cref="StampActor.None"/> records no actor. The override is total: an entity whose
    /// actor ids are <c>AccountId</c> records <see cref="StampActor.AccountId"/> even when it is
    /// <see langword="null"/>.
    /// </param>
    /// <returns>The same <paramref name="entry"/>.</returns>
    /// <remarks>
    /// The override belongs to the entity instance and never changes how other entities of the same save are stamped.
    /// It lasts until a save that includes the entity succeeds, so a save that throws and is called again records the
    /// same actor. The timestamps are still stamped, and an actor id the save sets explicitly, for example through
    /// <c>Update(now, byId, by)</c>, still wins. To record one actor for every entity an operation saves, use
    /// <see cref="ICurrentStampActor.Change"/> instead.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="entry"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The entity has no audit actor id.</exception>
    public static TEntry StampAs<TEntry>(this TEntry entry, StampActor actor)
        where TEntry : EntityEntry
    {
        Argument.IsNotNull(entry);
        Argument.IsTrue(
            entry.Entity
                is ICreateAudit<UserId>
                    or ICreateAudit<AccountId>
                    or IUpdateAudit<UserId>
                    or IUpdateAudit<AccountId>
                    or IDeleteAudit<UserId>
                    or IDeleteAudit<AccountId>,
            $"{entry.Metadata.DisplayName()} does not implement ICreateAudit, IUpdateAudit, or IDeleteAudit with "
                + "UserId or AccountId.",
            nameof(entry)
        );

        HeadlessEntryStampActors.Set(entry.Entity, actor);

        return entry;
    }
}
