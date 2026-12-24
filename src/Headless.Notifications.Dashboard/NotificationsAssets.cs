// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Dashboard;
using Microsoft.Extensions.FileProviders;

namespace Headless.Notifications;

/// <summary>
/// The Notifications module's UI build: its manifest, entry, and view chunk with their precompressed siblings, embedded
/// in this package from <c>wwwroot/dist/modules/notifications</c>, which the module package's pnpm build writes.
/// </summary>
internal static class NotificationsAssets
{
    /// <summary>The manifest-resource prefix the package's build gives the module's output folder.</summary>
    public const string EmbeddedNamespace = "Headless.Notifications.wwwroot.dist.modules.notifications";

    public static DashboardModuleAssets Create()
    {
        return new DashboardModuleAssets
        {
            Files = new EmbeddedFileProvider(typeof(NotificationsAssets).Assembly, EmbeddedNamespace),
        };
    }
}
