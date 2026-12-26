// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>
/// Declares and allows development-only rules. A host whose environment is neither <c>Development</c> nor <c>Test</c>
/// fails to start, and its <c>check</c> and <c>describe</c> verbs fail, while a declared rule is triggered and not
/// allowed.
/// </summary>
/// <remarks>
/// Only <c>Development</c> and <c>Test</c>, compared without case, accept a development-only setting. <c>Staging</c>,
/// <c>Production</c>, and any other name, such as <c>Testing</c> or <c>Local</c>, do not. A host built without an
/// environment, such as <c>Host.CreateApplicationBuilder()</c> with no <c>DOTNET_ENVIRONMENT</c>, runs as
/// <c>Production</c>.
/// </remarks>
[PublicAPI]
public static class HeadlessDevelopmentOnlyRuleServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Declares a rule that a host outside <c>Development</c> and <c>Test</c> fails on while it is registered and
        /// not allowed.
        /// </summary>
        /// <param name="ruleId">The stable rule ID, such as <see cref="DevelopmentOnlyRules.EmailsDev" />.</param>
        /// <param name="reason">Why the setting is unsafe in a deployed host and what replaces it, quoted in the failure.</param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <remarks>Declaring an ID again adds nothing; the first declaration wins.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="ruleId" /> or <paramref name="reason" /> is null, empty, or whitespace.</exception>
        public IServiceCollection AddDevelopmentOnlyRule(string ruleId, string reason)
        {
            return services._AddDevelopmentOnlyRule(ruleId, reason, isTriggered: null);
        }

        /// <summary>
        /// Declares a rule that a host outside <c>Development</c> and <c>Test</c> fails on when
        /// <paramref name="isTriggered" /> returns <see langword="true" /> and the rule is not allowed.
        /// </summary>
        /// <param name="ruleId">The stable rule ID, such as <see cref="DevelopmentOnlyRules.JobsInMemoryPersistence" />.</param>
        /// <param name="reason">Why the setting is unsafe in a deployed host and what replaces it, quoted in the failure.</param>
        /// <param name="isTriggered">
        /// Reads the final registrations when the host starts, for a rule that depends on which registration wins rather
        /// than on its own. It must not resolve services.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <remarks>Declaring an ID again adds nothing; the first declaration wins.</remarks>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="isTriggered" /> is null.</exception>
        /// <exception cref="ArgumentException"><paramref name="ruleId" /> or <paramref name="reason" /> is null, empty, or whitespace.</exception>
        public IServiceCollection AddDevelopmentOnlyRule(
            string ruleId,
            string reason,
            Func<IServiceCollection, bool> isTriggered
        )
        {
            Argument.IsNotNull(isTriggered);

            return services._AddDevelopmentOnlyRule(ruleId, reason, isTriggered);
        }

        /// <summary>
        /// Allows development-only rules bound from the <see cref="DevelopmentOnlyRuleOptions.SectionPath" />
        /// (<c>Headless:DevelopmentOnly</c>) configuration section, so a deployment accepts a rule without a code change.
        /// </summary>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> is null.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureDevelopmentOnlyRules()
        {
            Argument.IsNotNull(services);

            return services.Configure<DevelopmentOnlyRuleOptions, DevelopmentOnlyRuleOptionsValidator>(
                DevelopmentOnlyRuleOptions.SectionPath
            );
        }

        /// <summary>Allows development-only rules, so a host outside <c>Development</c> and <c>Test</c> starts with them triggered.</summary>
        /// <param name="configure">Adds rule IDs, for example <c>options.AllowOutsideDevelopment(DevelopmentOnlyRules.FencingInMemory)</c>.</param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="configure" /> is null.</exception>
        public IServiceCollection ConfigureDevelopmentOnlyRules(Action<DevelopmentOnlyRuleOptions> configure)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configure);

            return services.Configure<DevelopmentOnlyRuleOptions, DevelopmentOnlyRuleOptionsValidator>(configure);
        }

        /// <summary>
        /// Allows development-only rules from configuration, so a deployment accepts a rule without a code change.
        /// </summary>
        /// <param name="configuration">
        /// The section that holds <see cref="DevelopmentOnlyRuleOptions.AllowedRules" />, for example
        /// <c>builder.Configuration.GetSection("Headless:DevelopmentOnly")</c> over
        /// <c>{ "Headless": { "DevelopmentOnly": { "AllowedRules": [ "Fencing.InMemory" ] } } }</c>.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection" /> for chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="services" /> or <paramref name="configuration" /> is null.</exception>
        [RequiresUnreferencedCode(HostingTrimmingMessages.ConfigurationBinding)]
        [RequiresDynamicCode(HostingTrimmingMessages.ConfigurationBindingDynamicCode)]
        public IServiceCollection ConfigureDevelopmentOnlyRules(IConfiguration configuration)
        {
            Argument.IsNotNull(services);
            Argument.IsNotNull(configuration);

            return services.Configure<DevelopmentOnlyRuleOptions, DevelopmentOnlyRuleOptionsValidator>(configuration);
        }

        private IServiceCollection _AddDevelopmentOnlyRule(
            string ruleId,
            string reason,
            Func<IServiceCollection, bool>? isTriggered
        )
        {
            Argument.IsNotNull(services);
            Argument.IsNotNullOrWhiteSpace(ruleId);
            Argument.IsNotNullOrWhiteSpace(reason);

            // Idempotent by validator type, so one check covers every rule declared in the host.
            services.AddStartupValidator<DevelopmentOnlyRuleStartupValidator>();
            services.AddOptions<DevelopmentOnlyRuleOptions>();

            _GetOrAddRegistry(services).Add(new DevelopmentOnlyRule(ruleId, reason, isTriggered));

            return services;
        }
    }

    // Registered as an instance so later declarations append to the object the container hands to the validator.
    private static DevelopmentOnlyRuleRegistry _GetOrAddRegistry(IServiceCollection services)
    {
        var existing = services.FirstOrDefault(static descriptor =>
            descriptor.ServiceType == typeof(DevelopmentOnlyRuleRegistry)
        );

        if (existing?.ImplementationInstance is DevelopmentOnlyRuleRegistry registry)
        {
            return registry;
        }

        registry = new DevelopmentOnlyRuleRegistry(services);
        services.AddSingleton(registry);

        return registry;
    }
}
