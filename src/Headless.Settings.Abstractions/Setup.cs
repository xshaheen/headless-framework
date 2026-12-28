// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Settings;

/// <summary>Registers the classes that define an application's settings.</summary>
public static class SetupSettingDefinitions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <typeparamref name="T"/> as a setting definition provider. The module generated for a project calls it
        /// for every provider of the project. Call it yourself only for a project without a module.
        /// </summary>
        /// <remarks>
        /// The provider is a singleton unless the application registers the class itself with another lifetime, and a second call for the same class adds nothing. Providers run in registration order, and a later one overwrites a setting that an earlier one defined.
        /// </remarks>
        /// <typeparam name="T">The class that defines the settings.</typeparam>
        /// <returns>The same <see cref="IServiceCollection" /> instance.</returns>
        /// <exception cref="ArgumentNullException">The service collection is <see langword="null"/>.</exception>
        public IServiceCollection AddSettingDefinitionProvider<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T
        >()
            where T : class, ISettingDefinitionProvider
        {
            Argument.IsNotNull(services);

            ModuleServices.AddRole<ISettingDefinitionProvider, T>(services, ServiceLifetime.Singleton);

            return services;
        }
    }
}
