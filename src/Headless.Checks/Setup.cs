// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>Adds the module the build generates for each project.</summary>
[PublicAPI]
public static class SetupModules
{
    /// <summary>
    /// Registers everything the project that owns <typeparamref name="TModule"/> declares, such as its endpoint groups.
    /// Call it once per project, with the <c>AppModule</c> class in that project's own namespace.
    /// </summary>
    /// <remarks>
    /// The call stays the same when the project gains a feature. A second call for the same module adds nothing, so a
    /// library may add its own module in its setup while its host adds it too.
    /// </remarks>
    /// <typeparam name="TModule">The generated module, such as <c>Orders.Application.AppModule</c>.</typeparam>
    /// <param name="services">The service collection to register in.</param>
    /// <returns><paramref name="services"/> for chaining.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="services"/> is <see langword="null"/>.</exception>
    public static IServiceCollection AddModule<TModule>(this IServiceCollection services)
        where TModule : IModule
    {
        Argument.IsNotNull(services);

        // The collection itself records what was added: a static record would leak between hosts in one process.
        if (
            services.Any(static descriptor =>
                descriptor.ServiceType == typeof(AddedModule)
                && descriptor.ImplementationInstance is AddedModule added
                && added.Module == typeof(TModule)
            )
        )
        {
            return services;
        }

        services.AddSingleton(new AddedModule(typeof(TModule)));
        TModule.Register(services);

        return services;
    }
}
