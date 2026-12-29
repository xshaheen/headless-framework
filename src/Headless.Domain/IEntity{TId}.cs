// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;

namespace Headless.Domain;

/// <summary>Defines an entity with a strongly typed primary key named <c>Id</c>.</summary>
/// <typeparam name="TId">The primary key type.</typeparam>
public interface IEntity<out TId> : IEntity
    where TId : IEquatable<TId> // The 'notnull' constraint is redundant because type parameter 'TId' is constrained by non-nullable type 'IEquatable<TId>'
{
    /// <summary>Gets the unique identifier for this entity.</summary>
    TId Id { get; }
}

/// <summary>Provides a base implementation for entities with a single primary key.</summary>
public abstract class Entity<TId> : Entity, IEntity<TId>
    where TId : IEquatable<TId> // The 'notnull' constraint is redundant because type parameter 'TId' is constrained by non-nullable type 'IEquatable<TId>'
{
    /// <summary>Initializes a new instance of the <see cref="Entity{TId}"/> class.</summary>
    protected Entity() { }

    /// <summary>Initializes a new instance of the <see cref="Entity{TId}"/> class with the specified identifier.</summary>
    /// <param name="id">The unique identifier for this entity.</param>
    [SetsRequiredMembers]
    protected Entity(TId id)
    {
        Id = id;
    }

    /// <summary>Gets the unique identifier for this entity.</summary>
    public required TId Id { get; init; }

    /// <inheritdoc/>
    public override IReadOnlyList<object> GetKeys()
    {
        return [Id];
    }

    /// <inheritdoc/>
    protected override bool EqualityComponentsEqual(Entity other)
    {
        return EqualityComparer<TId>.Default.Equals(Id, ((Entity<TId>)other).Id);
    }

    /// <inheritdoc/>
    protected override void BuildHashCode(ref HashCode hash)
    {
        hash.Add(Id);
    }

    /// <summary>Returns a diagnostic string of the form <c>[ENTITY: TypeName] Id = &lt;id&gt;</c>.</summary>
    public override string ToString()
    {
        return $"[ENTITY: {GetType().Name}] Id = {Id}";
    }
}
