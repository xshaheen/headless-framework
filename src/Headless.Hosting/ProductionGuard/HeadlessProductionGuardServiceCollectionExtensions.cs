// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// Declares and acknowledges production guard rules. A host whose environment is <c>Production</c> fails to start, and
/// its <c>check</c> and <c>describe</c> verbs fail, while a declared rule is triggered and not acknowledged.
/// </summary>
/// <remarks>
/// Only <c>IHostEnvironment.IsProduction()</c> is guarded. <c>Development</c>, <c>Test</c>, <c>Staging</c>, and any other
/// name, including a custom one such as <c>prod</c>, start as before. A host built without an environment, such as
/// <c>Host.CreateApplicationBuilder()</c> with no <c>DOTNET_ENVIRONMENT</c>, runs as <c>Production</c>.
/// </remarks>
[PublicAPI]
public static class HeadlessProductionGuardServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Declares a rule that a <c>Production</c> host fails on while it is registered and not acknowledged.
        /// </summary>
        /// <param name="ruleId">The stable rule ID, such as <see cref="ProductionGuardRules.EmailsDev" />.</param>
        /// <param name="reason">Why the setting is unsafe in Production and what replaces it, quoted in the failure.</param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <remarks>Declaring an ID again adds nothing; the first declaration wins.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="ruleId" /> or <paramref name="reason" /> is null, empty, or whitespace.</exception>
        public IServiceCollection AddProductionGuardRule(string ruleId, string reason)
        {
            return services._AddProductionGuardRule(ruleId, reason, isTriggered: null);
        }

        /// <summary>
        /// Declares a rule that a <c>Production</c> host fails on when <paramref name="isTriggered" /> returns
        /// <see langword="true" /> and the rule is not acknowledged.
        /// </summary>
        /// <param name="ruleId">The stable rule ID, such as <see cref="ProductionGuardRules.JobsInMemoryPersistence" />.</param>
        /// <param name="reason">Why the setting is unsafe in Production and what replaces it, quoted in the failure.</param>
        /// <param name="isTriggered">
        /// Reads the final registrations when the host starts, for a rule that depends on which registration wins rather
        /// than on its own. It must not resolve services.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <remarks>Declaring an ID again adds nothing; the first declaration wins.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="isTriggered" /> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="ruleId" /> or <paramref name="reason" /> is null, empty, or whitespace.</exception>
        public IServiceCollection AddProductionGuardRule(
            string ruleId,
            string reason,
            Func<IServiceCollection, bool> isTriggered
        )
        {
            Argument.IsNotNull(isTriggered);

            return services._AddProductionGuardRule(ruleId, reason, isTriggered);
        }

        /// <summary>
        /// Acknowledges production guard rules bound from the <see cref="ProductionGuardOptions.SectionPath" />
        /// (<c>ProductionGuard</c>) configuration section, so a deployment accepts a rule without a code change.
        /// </summary>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> is null.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureProductionGuard()
        {
            Argument.IsNotNull(services);

            return services.Configure<ProductionGuardOptions, ProductionGuardOptionsValidator>(
                ProductionGuardOptions.SectionPath
            );
        }

        /// <summary>Acknowledges production guard rules, so a <c>Production</c> host starts with them triggered.</summary>
        /// <param name="configure">Adds rule IDs, for example <c>options.AllowInProduction(ProductionGuardRules.FencingInMemory)</c>.</param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="configure" /> is null.</exception>
        public IServiceCollection ConfigureProductionGuard(Action<ProductionGuardOptions> configure)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configure);

            return services.Configure<ProductionGuardOptions, ProductionGuardOptionsValidator>(configure);
        }

        /// <summary>
        /// Acknowledges production guard rules from configuration, so a deployment accepts a rule without a code change.
        /// </summary>
        /// <param name="configuration">
        /// The section that holds <see cref="ProductionGuardOptions.AllowedRules" />, for example
        /// <c>builder.Configuration.GetSection("ProductionGuard")</c> over <c>{ "ProductionGuard": { "AllowedRules": [ "Fencing.InMemory" ] } }</c>.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="configuration" /> is null.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureProductionGuard(IConfiguration configuration)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configuration);

            return services.Configure<ProductionGuardOptions, ProductionGuardOptionsValidator>(configuration);
        }

        private IServiceCollection _AddProductionGuardRule(
            string ruleId,
            string reason,
            Func<IServiceCollection, bool>? isTriggered
        )
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(ruleId);
            Argument.IsNotNullOrWhiteSpace(reason);

            // Idempotent by validator type, so one check covers every rule declared in the host.
            services.AddStartupValidator<ProductionGuardStartupValidator>();
            services.AddOptions<ProductionGuardOptions>();

            _GetOrAddRegistry(services).Add(new ProductionGuardRule(ruleId, reason, isTriggered));

            return services;
        }
    }

    // Registered as an instance so later declarations append to the object the container hands to the validator.
    private static ProductionGuardRegistry _GetOrAddRegistry(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(static descriptor =>
            descriptor.ServiceType == typeof(ProductionGuardRegistry)
        );

        if (existing?.ImplementationInstance is ProductionGuardRegistry registry)
        {
            return registry;
        }

        registry = new ProductionGuardRegistry(services);
        services.AddSingleton(registry);

        return registry;
    }
}
