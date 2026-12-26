// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Domain;

namespace Headless.EntityFramework;

/// <summary>The four lifecycle events of one entity type.</summary>
internal abstract class EntityLifecycleEvents
{
    private static readonly ConditionalWeakTable<Type, EntityLifecycleEvents> _ByEntityType = [];

    // A save knows its entities only as objects, so the first one of each type closes the events over it.
    private static readonly ConditionalWeakTable<Type, EntityLifecycleEvents>.CreateValueCallback _Create =
        static entityType =>
            RuntimeGenericType.Create<EntityLifecycleEvents>(typeof(EntityLifecycleEvents<>), entityType);

    public abstract EntityLifecycleEvent Created { get; }

    public abstract EntityLifecycleEvent Updated { get; }

    public abstract EntityLifecycleEvent Deleted { get; }

    public abstract EntityLifecycleEvent Changed { get; }

    /// <summary>The events of the exact type <paramref name="entityType"/>.</summary>
    public static EntityLifecycleEvents Of(Type entityType) => _ByEntityType.GetValue(entityType, _Create);
}

/// <summary>Builds the lifecycle payloads with code the compiler wrote.</summary>
internal sealed class EntityLifecycleEvents<TEntity> : EntityLifecycleEvents
    where TEntity : class
{
    public override EntityLifecycleEvent Created { get; } =
        new(typeof(EntityCreatedEventData<TEntity>), static entity => new EntityCreatedEventData<TEntity>(
            (TEntity)entity
        ));

    public override EntityLifecycleEvent Updated { get; } =
        new(typeof(EntityUpdatedEventData<TEntity>), static entity => new EntityUpdatedEventData<TEntity>(
            (TEntity)entity
        ));

    public override EntityLifecycleEvent Deleted { get; } =
        new(typeof(EntityDeletedEventData<TEntity>), static entity => new EntityDeletedEventData<TEntity>(
            (TEntity)entity
        ));

    public override EntityLifecycleEvent Changed { get; } =
        new(typeof(EntityChangedEventData<TEntity>), static entity => new EntityChangedEventData<TEntity>(
            (TEntity)entity
        ));
}
