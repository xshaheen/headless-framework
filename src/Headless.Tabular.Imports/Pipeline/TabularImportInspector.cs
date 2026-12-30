// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular.Storage;

namespace Headless.Tabular.Pipeline;

/// <summary>Read-only inspection API over persisted tabular import runs in the current tenant scope.</summary>
internal sealed class TabularImportInspector(ITabularImportStore store, TabularRequestResolver resolver)
    : ITabularImportInspector
{
    public ValueTask<TabularImportRun?> GetAsync(string importId, CancellationToken cancellationToken = default)
    {
        var key = resolver.ResolveKey(importId);
        return store.GetAsync(key, cancellationToken);
    }

    public ValueTask<TabularImportPage> ListAsync(
        TabularImportQuery? query = null,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = resolver.ResolveTenantId();
        var effective = query ?? new TabularImportQuery();
        if (effective.ImportType is { Length: > 0 })
        {
            TabularRequestResolver.ValidateImportType(effective.ImportType);
        }

        if (effective.OwnerId is { Length: > 0 })
        {
            TabularRequestResolver.ValidatePortableKeyText(
                effective.OwnerId,
                TabularImportFieldLimits.OwnerIdMaxLength,
                allowEmpty: false,
                nameof(TabularImportQuery.OwnerId)
            );
        }

        if (effective.ContentSha256 is { Length: > 0 })
        {
            var normalizedSha = TabularRequestResolver.NormalizeAndValidateSha256(
                effective.ContentSha256,
                nameof(TabularImportQuery.ContentSha256)
            );
            effective = effective with { ContentSha256 = normalizedSha };
        }

        return store.ListAsync(tenantId, effective, cancellationToken);
    }

    public ValueTask<TabularImportRowResultPage> ListRowResultsAsync(
        string importId,
        TabularImportRowResultQuery? query = null,
        CancellationToken cancellationToken = default
    )
    {
        var key = resolver.ResolveKey(importId);
        return store.ListRowResultsAsync(key, query ?? new TabularImportRowResultQuery(), cancellationToken);
    }

    public ValueTask<TabularImportStatusCounts> GetCountsAsync(
        string? importType = null,
        CancellationToken cancellationToken = default
    )
    {
        var tenantId = resolver.ResolveTenantId();
        if (importType is { Length: > 0 })
        {
            TabularRequestResolver.ValidateImportType(importType);
        }

        return store.GetCountsAsync(tenantId, importType, cancellationToken);
    }
}
