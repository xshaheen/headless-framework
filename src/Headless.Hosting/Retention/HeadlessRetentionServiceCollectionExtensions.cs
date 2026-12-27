// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Headless.Hosting;

/// <summary>Registers <see cref="IRetentionTarget"/>s and the shared <see cref="IRetentionRunner"/>.</summary>
[PublicAPI]
public static class HeadlessRetentionServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <typeparamref name="TTarget"/> as a transient <see cref="IRetentionTarget"/> and ensures the
        /// shared <see cref="IRetentionRunner"/> and its metrics are registered. Registering the same type again does
        /// nothing.
        /// </summary>
        /// <typeparam name="TTarget">The retention target type to register.</typeparam>
        /// <returns>The same service collection.</returns>
        public IServiceCollection AddRetentionTarget<
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TTarget
        >()
            where TTarget : class, IRetentionTarget
        {
            Argument.IsNotNull(services);

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<RetentionMetrics>();
            services.TryAddSingleton<IRetentionRunner, RetentionRunner>();

            var alreadyRegistered = services
                .Select(static d => d.ImplementationInstance)
                .OfType<RetentionTargetRegistration>()
                .Any(r => r.TargetType == typeof(TTarget));

            if (!alreadyRegistered)
            {
                services.AddSingleton(new RetentionTargetRegistration(typeof(TTarget)));
                services.AddTransient<IRetentionTarget, TTarget>();
                services.TryAddTransient<TTarget>();
            }

            return services;
        }
    }

    internal sealed record RetentionTargetRegistration(Type TargetType);
}
