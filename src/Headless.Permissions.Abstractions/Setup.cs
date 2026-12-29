// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Permissions;

/// <summary>Registers the classes that define an application's permissions.</summary>
public static class SetupPermissionDefinitions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <typeparamref name="T"/> as a permission definition provider. The module generated for a project calls it
        /// for every provider of the project. Call it yourself only for a project without a module.
        /// </summary>
        /// <remarks>
        /// The provider is a singleton unless the application registers the class itself with another lifetime, and a second call for the same class adds nothing. Two providers that define the same permission make the first use of the definitions, and the start of the host, throw <see cref="InvalidOperationException"/>.
        /// </remarks>
        /// <typeparam name="T">The class that defines the permissions.</typeparam>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddPermissionDefinitionProvider<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T
        >()
            where T : class, IPermissionDefinitionProvider
        {
            Argument.IsNotNull(services);

            ModuleServices.AddRole<IPermissionDefinitionProvider, T>(services, ServiceLifetime.Singleton);

            return services;
        }
    }
}
