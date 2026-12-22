// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.RateLimiting;

/// <summary>
/// Service-collection extensions that register <see cref="IAttemptLimiter"/>, <see cref="IAttemptLimiterStore"/> and
/// <see cref="AttemptSubjectFingerprinter"/>, once for the host and once per named limiter.
/// </summary>
[PublicAPI]
public static class SetupAttemptLimiter
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers <see cref="IAttemptLimiter"/> and binds <see cref="AttemptLimiterOptions"/> from the canonical
        /// <see cref="AttemptLimiterOptions.SectionPath"/> (<c>Headless:RateLimiting</c>) configuration section.
        /// Options are validated at host startup.
        /// </summary>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddAttemptLimiter()
        {
            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(
                AttemptLimiterOptions.SectionPath
            );
            return services._AddAttemptLimiterCore();
        }

        /// <summary>
        /// Registers <see cref="IAttemptLimiter"/> and binds <see cref="AttemptLimiterOptions"/> from the supplied
        /// configuration section. Options are validated at host startup.
        /// </summary>
        /// <param name="configuration">The configuration section to bind to <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddAttemptLimiter(IConfiguration configuration)
        {
            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(configuration);
            return services._AddAttemptLimiterCore();
        }

        /// <summary>
        /// Registers <see cref="IAttemptLimiter"/> and configures <see cref="AttemptLimiterOptions"/> through the
        /// supplied delegate. Options are validated at host startup.
        /// </summary>
        /// <param name="setupAction">Delegate that configures <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddAttemptLimiter(Action<AttemptLimiterOptions> setupAction)
        {
            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(setupAction);
            return services._AddAttemptLimiterCore();
        }

        /// <summary>
        /// Registers <see cref="IAttemptLimiter"/> and configures <see cref="AttemptLimiterOptions"/> through the
        /// supplied delegate, which receives the <see cref="IServiceProvider"/> to read a secret store. Options are
        /// validated at host startup.
        /// </summary>
        /// <param name="setupAction">Delegate that configures <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddAttemptLimiter(Action<AttemptLimiterOptions, IServiceProvider> setupAction)
        {
            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(setupAction);
            return services._AddAttemptLimiterCore();
        }

        /// <summary>
        /// Registers a limiter under the key <paramref name="name"/>, beside the default one and any other keyed one,
        /// and binds its <see cref="AttemptLimiterOptions"/> from the <c>Headless:RateLimiting:{name}</c>
        /// configuration section. A keyed limiter never inherits a value from the default section.
        /// </summary>
        /// <remarks>
        /// Registers keyed <see cref="IAttemptLimiter"/>, <see cref="IAttemptLimiterStore"/>,
        /// <see cref="AttemptSubjectFingerprinter"/>, and <see cref="IAttemptPurposeCatalog"/>, and leaves the unkeyed
        /// ones alone. Set <see cref="AttemptLimiterOptions.CacheName"/> to give the limiter its own cache: the key
        /// alone separates no counters, so two limiters that share a cache, a <see cref="AttemptLimiterOptions.KeyPrefix"/>,
        /// and a <see cref="AttemptLimiterOptions.SubjectKey"/> charge the same ones.
        /// </remarks>
        /// <param name="name">
        /// The service key, which is also the options name. Resolve the limiter with
        /// <c>[FromKeyedServices(name)] IAttemptLimiter</c>.
        /// </param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddKeyedAttemptLimiter(string name)
        {
            Argument.IsNotNullOrWhiteSpace(name);

            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(
                ConfigurationPath.Combine(AttemptLimiterOptions.SectionPath, name),
                name
            );
            return services._AddKeyedAttemptLimiterCore(name);
        }

        /// <summary>
        /// Registers a limiter under the key <paramref name="name"/> and binds its
        /// <see cref="AttemptLimiterOptions"/> from the supplied configuration section. See
        /// <see cref="AddKeyedAttemptLimiter(IServiceCollection, string)"/>.
        /// </summary>
        /// <param name="name">
        /// The service key, which is also the options name. Resolve the limiter with
        /// <c>[FromKeyedServices(name)] IAttemptLimiter</c>.
        /// </param>
        /// <param name="configuration">The configuration section to bind to the limiter's <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddKeyedAttemptLimiter(string name, IConfiguration configuration)
        {
            Argument.IsNotNullOrWhiteSpace(name);
            Argument.IsNotNull(configuration);

            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(configuration, name);
            return services._AddKeyedAttemptLimiterCore(name);
        }

        /// <summary>
        /// Registers a limiter under the key <paramref name="name"/> and configures its
        /// <see cref="AttemptLimiterOptions"/> through the supplied delegate. See
        /// <see cref="AddKeyedAttemptLimiter(IServiceCollection, string)"/>.
        /// </summary>
        /// <param name="name">
        /// The service key, which is also the options name. Resolve the limiter with
        /// <c>[FromKeyedServices(name)] IAttemptLimiter</c>.
        /// </param>
        /// <param name="setupAction">Delegate that configures the limiter's <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddKeyedAttemptLimiter(string name, Action<AttemptLimiterOptions> setupAction)
        {
            Argument.IsNotNullOrWhiteSpace(name);
            Argument.IsNotNull(setupAction);

            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(setupAction, name);
            return services._AddKeyedAttemptLimiterCore(name);
        }

        /// <summary>
        /// Registers a limiter under the key <paramref name="name"/> and configures its
        /// <see cref="AttemptLimiterOptions"/> through the supplied delegate, which receives the
        /// <see cref="IServiceProvider"/> to read a secret store. See
        /// <see cref="AddKeyedAttemptLimiter(IServiceCollection, string)"/>.
        /// </summary>
        /// <param name="name">
        /// The service key, which is also the options name. Resolve the limiter with
        /// <c>[FromKeyedServices(name)] IAttemptLimiter</c>.
        /// </param>
        /// <param name="setupAction">Delegate that configures the limiter's <see cref="AttemptLimiterOptions"/>.</param>
        /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
        /// <exception cref="ArgumentException"><paramref name="name"/> is empty or white space.</exception>
        /// <exception cref="OptionsValidationException">
        /// Thrown at host startup when <see cref="AttemptLimiterOptions.SubjectKey"/> is missing or shorter than
        /// <see cref="AttemptLimiterOptions.MinSubjectKeyBytes"/>.
        /// </exception>
        public IServiceCollection AddKeyedAttemptLimiter(
            string name,
            Action<AttemptLimiterOptions, IServiceProvider> setupAction
        )
        {
            Argument.IsNotNullOrWhiteSpace(name);
            Argument.IsNotNull(setupAction);

            services.Configure<AttemptLimiterOptions, AttemptLimiterOptionsValidator>(setupAction, name);
            return services._AddKeyedAttemptLimiterCore(name);
        }

        private IServiceCollection _AddAttemptLimiterCore()
        {
            // The cache is chosen by AttemptLimiterOptions.CacheName, which is only known once options bind, so the
            // registration and single-tier checks run at startup instead of through RequireRegisteredService<ICache>.
            services.AddStartupValidator<AttemptLimiterCacheStartupValidator>();

            services.TryAddSingleton(TimeProvider.System);
            services.TryAddSingleton<IAttemptPurposeCatalog, OptionsAttemptPurposeCatalog>();
            services.TryAddSingleton(provider => new AttemptSubjectFingerprinter(
                provider.GetRequiredService<IOptions<AttemptLimiterOptions>>()
            ));
            services.AddHeadlessGuidGenerator();
            services.TryAddSingleton<IAttemptLimiterStore>(provider =>
            {
                var options = provider.GetRequiredService<IOptions<AttemptLimiterOptions>>();
                var cache = AttemptLimiterCacheStartupValidator.ResolveCache(provider, options.Value);

                return new AttemptLimiterStore(
                    cache,
                    options.Value.KeyPrefix,
                    provider.GetRequiredService<AttemptSubjectFingerprinter>()
                );
            });
            services.TryAddSingleton<IAttemptLimiter, CacheAttemptLimiter>();

            return services;
        }

        private IServiceCollection _AddKeyedAttemptLimiterCore(string name)
        {
            // One check per limiter, because each selects its own cache, and only one however often the name is
            // configured, so a single mistake is reported once.
            if (
                !services.Any(d =>
                    d.ServiceType == typeof(AttemptLimiterCacheStartupValidator) && Equals(d.ServiceKey, name)
                )
            )
            {
                services.AddKeyedSingleton(name, (provider, _) =>
                    new AttemptLimiterCacheStartupValidator(_GetOptions(provider, name), provider, name)
                );
                services.AddStartupValidator(provider =>
                    provider.GetRequiredKeyedService<AttemptLimiterCacheStartupValidator>(name)
                );
            }

            services.TryAddSingleton(TimeProvider.System);
            services.AddHeadlessGuidGenerator();
            services.TryAddKeyedSingleton<IAttemptPurposeCatalog>(name, (provider, _) =>
                new OptionsAttemptPurposeCatalog(_GetOptions(provider, name))
            );
            services.TryAddKeyedSingleton(name, (provider, _) =>
                new AttemptSubjectFingerprinter(_GetOptions(provider, name))
            );
            services.TryAddKeyedSingleton<IAttemptLimiterStore>(name, (provider, _) =>
            {
                var options = _GetOptions(provider, name).Value;

                return new AttemptLimiterStore(
                    AttemptLimiterCacheStartupValidator.ResolveCache(provider, options),
                    options.KeyPrefix,
                    provider.GetRequiredKeyedService<AttemptSubjectFingerprinter>(name)
                );
            });
            services.TryAddKeyedSingleton<IAttemptLimiter>(name, (provider, _) =>
                new CacheAttemptLimiter(
                    provider.GetRequiredKeyedService<IAttemptLimiterStore>(name),
                    provider.GetRequiredService<TimeProvider>(),
                    provider.GetRequiredService<IGuidGenerator>()
                )
            );

            return services;
        }
    }

    private static NamedOptions _GetOptions(IServiceProvider provider, string name) =>
        new(provider.GetRequiredService<IOptionsMonitor<AttemptLimiterOptions>>(), name);

    // Reads the options on first use, as IOptions<T> does. Invalid options then fail inside the startup check, which
    // reports them with every other failed check, instead of failing while the container builds the checks.
    private sealed class NamedOptions(IOptionsMonitor<AttemptLimiterOptions> monitor, string name)
        : IOptions<AttemptLimiterOptions>
    {
        public AttemptLimiterOptions Value => monitor.Get(name);
    }
}
