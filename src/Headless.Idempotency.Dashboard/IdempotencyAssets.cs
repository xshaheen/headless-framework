// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Microsoft.Extensions.FileProviders;

namespace Headless.Idempotency;

/// <summary>
/// The Idempotency module's UI build: its manifest, entry, and view chunk with their precompressed siblings, embedded
/// in this package from <c>wwwroot/dist/modules/idempotency</c>, which the module package's pnpm build writes.
/// </summary>
internal static class IdempotencyAssets
{
    /// <summary>The manifest-resource prefix the package's build gives the module's output folder.</summary>
    public const string EmbeddedNamespace = "Headless.Idempotency.wwwroot.dist.modules.idempotency";

    public static DashboardModuleAssets Create()
    {
        return new DashboardModuleAssets
        {
            Files = new EmbeddedFileProvider(typeof(IdempotencyAssets).Assembly, EmbeddedNamespace),
        };
    }
}
