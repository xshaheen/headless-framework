// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.EntityFramework.Internal;

/// <summary>Finds at the start a store whose own rows raise domain events that nothing can dispatch.</summary>
internal static class DomainEventDispatcherCheck
{
    /// <summary>
    /// Throws when <paramref name="context" /> dispatches the lifecycle events of the rows a framework store saves and no
    /// <see cref="IDomainEventDispatcher" /> is registered, because the first save is then certain to throw.
    /// </summary>
    /// <param name="context">The context the store writes to. A plain <see cref="DbContext" /> raises no events.</param>
    /// <param name="services">The provider of the host.</param>
    /// <param name="feature">The package named in the message.</param>
    public static void EnsureRegistered(DbContext context, IServiceProvider services, string feature)
    {
        if (
            context is not IHeadlessDbContext
            || services.GetService<HeadlessDbContextOptions>() is not { DispatchesLifecycleEvents: true }
            || services.GetService<IServiceProviderIsService>() is not { } registrations
            || registrations.IsService(typeof(IDomainEventDispatcher))
        )
        {
            return;
        }

        throw new InvalidOperationException(
            $"{feature}: the rows it saves raise domain events in `{context.GetType().FullName}`, and no IDomainEventDispatcher is registered, so the first save would throw. "
                + "Call `.AddDomainEvents()` on the registration of the context, or `services.AddHeadlessDomainEventDispatcher()`."
        );
    }
}
