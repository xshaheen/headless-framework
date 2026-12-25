// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Tabular.Storage;

namespace Headless.Tabular.Pipeline;

/// <summary>Lock-free read API over persisted tabular import runs in the current tenant scope.</summary>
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
        if (!string.IsNullOrWhiteSpace(effective.ImportType))
        {
            TabularRequestResolver.ValidateImportType(effective.ImportType);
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
        if (!string.IsNullOrWhiteSpace(importType))
        {
            TabularRequestResolver.ValidateImportType(importType);
        }

        return store.GetCountsAsync(tenantId, importType, cancellationToken);
    }
}
