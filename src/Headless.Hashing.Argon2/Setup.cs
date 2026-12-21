// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;

namespace Headless.Hashing;

/// <summary>Selects Argon2id as the algorithm that writes new secret hashes.</summary>
[PublicAPI]
public static class SetupArgon2SecretHashing
{
    extension(HeadlessSecretHasherSetupBuilder setup)
    {
        /// <summary>
        /// Selects Argon2id, binding <see cref="Argon2idHashOptions" /> from the canonical
        /// <see cref="Argon2idHashOptions.SectionPath" /> (<c>Headless:SecretHasher:Argon2id</c>) configuration section
        /// when present, or using the default cost parameters (the OWASP baseline: 19 MiB, 2 passes) otherwise.
        /// </summary>
        /// <returns>The same builder so calls can be chained.</returns>
        public HeadlessSecretHasherSetupBuilder UseArgon2id()
        {
            setup.RegisterExtension(
                new Argon2idOptionsExtension(static services =>
                {
                    services.Configure<Argon2idHashOptions>(
                        static (options, sp) =>
                        {
                            var section = sp.GetService<IConfiguration>()?.GetSection(Argon2idHashOptions.SectionPath);
                            if (section is not null && section.Exists())
                            {
                                section.Bind(options);
                            }
                        }
                    );
                    services.TrackOptionsConfigurationSection<Argon2idHashOptions>(Argon2idHashOptions.SectionPath);
                    services.AddSingleton<IOptionsChangeTokenSource<Argon2idHashOptions>>(static sp =>
                        sp.GetService<IConfiguration>() is { } configuration
                            ? new ConfigurationChangeTokenSource<Argon2idHashOptions>(
                                Options.DefaultName,
                                configuration.GetSection(Argon2idHashOptions.SectionPath)
                            )
                            : new NullChangeTokenSource()
                    );
                })
            );

            return setup;
        }

        /// <summary>Selects Argon2id, binding <see cref="Argon2idHashOptions" /> from configuration.</summary>
        /// <param name="config">The configuration section that binds <see cref="Argon2idHashOptions" />.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UseArgon2id(IConfiguration config)
        {
            Argument.IsNotNull(config);

            setup.RegisterExtension(new Argon2idOptionsExtension(s => s.BindOptions<Argon2idHashOptions>(config)));

            return setup;
        }

        /// <summary>Selects Argon2id, configuring <see cref="Argon2idHashOptions" /> with a delegate.</summary>
        /// <param name="configure">Configures <see cref="Argon2idHashOptions" />.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UseArgon2id(Action<Argon2idHashOptions> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Argon2idOptionsExtension(s => s.Configure(configure)));

            return setup;
        }

        /// <summary>
        /// Selects Argon2id, configuring <see cref="Argon2idHashOptions" /> with a delegate that can resolve services.
        /// </summary>
        /// <param name="configure">Configures <see cref="Argon2idHashOptions" /> using resolved services.</param>
        /// <returns>The same builder so calls can be chained.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessSecretHasherSetupBuilder UseArgon2id(Action<Argon2idHashOptions, IServiceProvider> configure)
        {
            Argument.IsNotNull(configure);

            setup.RegisterExtension(new Argon2idOptionsExtension(s => s.Configure(configure)));

            return setup;
        }
    }

    private sealed class Argon2idOptionsExtension(Action<IServiceCollection> configure)
        : ISecretHashAlgorithmOptionsExtension
    {
        public string AlgorithmId => SecretHashAlgorithms.Argon2id;

        public void AddServices(IServiceCollection services)
        {
            services.AddOptions<Argon2idHashOptions, Argon2idHashOptionsValidator>();
            configure(services);
            services.TryAddEnumerable(ServiceDescriptor.Singleton<ISecretHashAlgorithm, Argon2idSecretHashAlgorithm>());
        }
    }

    private sealed class NullChangeTokenSource : IOptionsChangeTokenSource<Argon2idHashOptions>, IChangeToken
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
