// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Microsoft.EntityFrameworkCore.ChangeTracking;

/// <summary>Extension methods for <see cref="PropertyEntry{TEntity,TProperty}" />.</summary>
[PublicAPI]
public static class HeadlessPropertyEntryExtensions
{
    /// <summary>
    /// Checks that a tracked concurrency token was loaded with the value the caller expects, then makes
    /// <paramref name="expected" /> the original value the save compares with the database row.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Call it after the entity is loaded and before any early return, so a stale request fails even when it changes
    /// nothing and no update is sent. Assigning <see cref="PropertyEntry{TEntity,TProperty}.OriginalValue" /> alone
    /// reports the mismatch only when a save writes the row.
    /// </para>
    /// <para>
    /// The check compares the loaded (original) value, not the current one, with the value comparer the model maps for
    /// the property, so a <c>byte[]</c> row version compares by content. A match marks nothing as modified. A mismatch
    /// leaves the entry unchanged. The check reads no database row: a writer that commits after the entity was loaded
    /// is still caught by the save, provided the save writes the row.
    /// </para>
    /// </remarks>
    /// <typeparam name="TEntity">The entity type.</typeparam>
    /// <typeparam name="TProperty">The token type.</typeparam>
    /// <param name="property">The concurrency token of an entity the context loaded and still tracks.</param>
    /// <param name="expected">The token the caller last read, such as the version a client sent back.</param>
    /// <exception cref="DbUpdateConcurrencyException">
    /// The loaded token differs from <paramref name="expected" />. Its <c>Entries</c> is empty, because no save
    /// failed.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The entity is detached or added, so it has no loaded token, or the property is not mapped as a concurrency
    /// token, so a save would not detect a competing update.
    /// </exception>
    /// <exception cref="ArgumentNullException"><paramref name="property" /> is <see langword="null" />.</exception>
    public static void RequireConcurrencyToken<TEntity, TProperty>(
        this PropertyEntry<TEntity, TProperty> property,
        TProperty expected
    )
        where TEntity : class
    {
        Argument.IsNotNull(property);

        var entity = property.EntityEntry;
        var name = $"{entity.Metadata.DisplayName()}.{property.Metadata.Name}";

        if (!property.Metadata.IsConcurrencyToken)
        {
            throw new InvalidOperationException(
                $"'{name}' is not a concurrency token, so a save would not detect a competing update. Map it with IsConcurrencyToken() or IsRowVersion()."
            );
        }

        if (entity.State is EntityState.Detached or EntityState.Added)
        {
            throw new InvalidOperationException(
                $"'{name}' cannot be checked while its entity is {entity.State}, because no token was loaded from the database. Load the entity with a tracking query first."
            );
        }

        if (!property.Metadata.GetValueComparer().Equals(property.OriginalValue, expected))
        {
            throw new DbUpdateConcurrencyException(
                $"The loaded concurrency token '{name}' does not match the expected one. The entity was changed after the caller read it."
            );
        }

        property.OriginalValue = expected;
    }
}
