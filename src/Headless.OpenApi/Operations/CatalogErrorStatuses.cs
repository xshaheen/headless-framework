// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.Primitives;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.OpenApi;

/// <summary>The status each error code of the application's catalogs answers with, by the kind the catalog states.</summary>
internal sealed class CatalogErrorStatuses
{
    // A code whose catalogs disagree on its kind maps to null.
    private readonly Dictionary<string, int?> _statuses = [with(StringComparer.Ordinal)];

    private CatalogErrorStatuses(IEnumerable<ResourceCatalogEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (entry is not { Kind: ResourceCatalogKind.Error, ErrorKind: { } kind })
            {
                continue;
            }

            var status = ErrorProblemDetails.GetStatusCode(kind);

            if (!_statuses.TryAdd(entry.Code, status) && _statuses[entry.Code] != status)
            {
                _statuses[entry.Code] = null;
            }
        }
    }

    public static CatalogErrorStatuses Read(IServiceProvider services)
    {
        var (assemblies, _) = WireContractAssemblyDiscovery.Discover(
            services,
            services.GetRequiredService<IApiDescriptionGroupCollectionProvider>().ApiDescriptionGroups.Items,
            services.GetRequiredService<IOptions<HeadlessOpenApiOptions>>().Value.ErrorCodeAssemblies
        );

        return new(HeadlessWireContract.ReadResourceCatalogs(assemblies));
    }

    public int? Find(string code) => _statuses.GetValueOrDefault(code);
}
