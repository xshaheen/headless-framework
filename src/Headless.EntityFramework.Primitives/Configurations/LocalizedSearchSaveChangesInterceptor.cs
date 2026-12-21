// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Headless.EntityFramework;

/// <summary>
/// EF Core save-changes interceptor that populates columns declared with
/// <c>HasLocalizedSearchColumn</c> on a plain <see cref="DbContext"/>.
/// </summary>
/// <remarks>
/// <c>HeadlessDbContext</c> runs the same sync inside its built-in save pipeline and does not need this
/// interceptor.
/// </remarks>
[PublicAPI]
public sealed class LocalizedSearchSaveChangesInterceptor : SaveChangesInterceptor
{
    /// <inheritdoc/>
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        if (eventData.Context is { } context)
        {
            HeadlessLocalizedSearchSync.SyncEntries(context.ChangeTracker);
        }

        return result;
    }

    /// <inheritdoc/>
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        if (eventData.Context is { } context)
        {
            HeadlessLocalizedSearchSync.SyncEntries(context.ChangeTracker);
        }

        return ValueTask.FromResult(result);
    }
}

internal static class HeadlessLocalizedSearchSync
{
    internal const string AnnotationName = "Headless:LocalizedSearchColumns";

    internal readonly record struct Mapping(string SourcePropertyName, string SearchPropertyName);

    internal static void SyncEntries(ChangeTracker changeTracker)
    {
        foreach (var entry in changeTracker.Entries())
        {
            SyncEntry(entry);
        }
    }

    internal static void SyncEntry(EntityEntry entry)
    {
        if (entry.State is not (EntityState.Added or EntityState.Modified))
        {
            return;
        }

        HashSet<string>? syncedSearchColumns = null;

        for (var entityType = entry.Metadata; entityType is not null; entityType = entityType.BaseType)
        {
            if (entityType.FindAnnotation(AnnotationName)?.Value is not List<Mapping> mappings)
            {
                continue;
            }

            for (var i = 0; i < mappings.Count; i++)
            {
                var mapping = mappings[i];

                // Derived-type mappings take precedence over base-type mappings targeting the same search column.
                if (entityType.BaseType is not null || syncedSearchColumns is not null)
                {
                    syncedSearchColumns ??= new HashSet<string>(StringComparer.Ordinal);
                    if (!syncedSearchColumns.Add(mapping.SearchPropertyName))
                    {
                        continue;
                    }
                }

                var sourceProperty = entry.Property(mapping.SourcePropertyName);

                if (entry.State == EntityState.Modified && !sourceProperty.IsModified)
                {
                    continue;
                }

                var searchText = (sourceProperty.CurrentValue as LocalizedText)?.ToSearchText();
                var searchProperty = entry.Property(mapping.SearchPropertyName);
                searchProperty.CurrentValue = searchText;

                if (entry.State == EntityState.Modified)
                {
                    searchProperty.IsModified = true;
                }
            }
        }
    }
}
