// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Hashing;

/// <summary>Selects PBKDF2-SHA256 as the algorithm that writes new secret hashes.</summary>
[PublicAPI]
public static class SetupPbkdf2SecretHashing
{
    extension(HeadlessSecretHasherSetupBuilder setup)
    {
        /// <summary>
        /// Selects PBKDF2-SHA256, binding <see cref="Pbkdf2Sha256HashOptions" /> from the canonical
        /// <see cref="Pbkdf2Sha256HashOptions.SectionPath" /> (<c>Headless:SecretHasher:Pbkdf2Sha256</c>) configuration
        /// section when present, or using the default cost parameters (600,000 iterations) otherwise.
        /// </summary>
        /// <returns>The same builder so calls can be chained.</returns>
        public HeadlessSecretHasherSetupBuilder UsePbkdf2Sha256()
        {
            setup.RegisterExtension(
                new Pbkdf2Sha256OptionsExtension(static services =>
                {
                    services.Configure<Pbkdf2Sha256HashOptions>(
                        static (options, sp) =>
                        {
                            var section = sp.GetService<IConfiguration>()
                                ?.GetSection(Pbkdf2Sha256HashOptions.SectionPath);
                            if (section is not null && section.Exists())
                            {
                                section.Bind(options);
                            }
                        }
                    );
                    services.TrackOptionsConfigurationSection<Pbkdf2Sha256HashOptions>(
                        Pbkdf2Sha256HashOptions.SectionPath
                    );
                    services.AddSingleton<IOptionsChangeTokenSource<Pbkdf2Sha256HashOptions>>(static sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<Pbkdf2Sha256HashOptions>(
                                Options.DefaultName,
                                configuration.GetSection(Pbkdf2Sha256HashOptions.SectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                })
            );

            return setup;
        }

        /// <summary>Selects PBKDF2-SHA256, binding <see cref="Pbkdf2Sha256HashOptions" /> from configuration.</summary>
        /// <param name="config">The configuration section that binds <see cref="Pbkdf2Sha256HashOptions" />.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UsePbkdf2Sha256(IConfiguration config)
        {
            Argument.IsNotNull(config);

            setup.RegisterExtension(
                new Pbkdf2Sha256OptionsExtension(s => s.BindOptions<Pbkdf2Sha256HashOptions>(config))
            );

            return setup;
        }

        /// <summary>Selects PBKDF2-SHA256, configuring <see cref="Pbkdf2Sha256HashOptions" /> with a delegate.</summary>
        /// <param name="configure">Configures <see cref="Pbkdf2Sha256HashOptions" />.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UsePbkdf2Sha256(Action<Pbkdf2Sha256HashOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Pbkdf2Sha256OptionsExtension(s => s.Configure(configure)));

            return setup;
        }

        /// <summary>
        /// Selects PBKDF2-SHA256, configuring <see cref="Pbkdf2Sha256HashOptions" /> with a delegate that can resolve
        /// services.
        /// </summary>
        /// <param name="configure">Configures <see cref="Pbkdf2Sha256HashOptions" /> using resolved services.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UsePbkdf2Sha256(
            Action<Pbkdf2Sha256HashOptions, IServiceProvider> configure
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Pbkdf2Sha256OptionsExtension(s => s.Configure(configure)));

            return setup;
        }
    }

    private sealed class Pbkdf2Sha256OptionsExtension(Action<IServiceCollection> configure)
        : ISecretHashAlgorithmOptionsExtension
    {
        public string AlgorithmId => SecretHashAlgorithms.Pbkdf2Sha256;

        public void AddServices(IServiceCollection services)
        {
            // The algorithm and its validated options are already registered for verification.
            configure(services);
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<Pbkdf2Sha256HashOptions>, IChangeToken
    {
        public string Name => Options.DefaultName;

        public bool HasChanged => false;

        public bool ActiveChangeCallbacks => false;

        public IChangeToken GetChangeToken() => this;

        public IDisposable RegisterChangeCallback(Action<object?> callback, object? state) => EmptyDisposable.Instance;

        private sealed class EmptyDisposable : IDisposable
        {
            public static readonly EmptyDisposable Instance = new();

            public void Dispose() { }
        }
    }
}
