// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Azure.Security.KeyVault.Keys;
using Headless.Checks;
using Headless.Encryption.AzureKeyVault;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Headless.Encryption;

/// <summary>Chooses an Azure Key Vault key as the encryption key-encryption key.</summary>
/// <remarks>
/// <para>
/// <c>UseAzureKeyVault</c> wraps with an RSA key, which any vault tier holds. <c>UseAzureKeyVaultAesKey</c> wraps with
/// an AES-256 key, which a Key Vault Premium vault or a Managed HSM holds; choose it when only an identity with the
/// key's wrapKey permission may produce a wrapped key the host accepts, because RSA wrapping needs only the public key.
/// </para>
/// <para>
/// The <see cref="KeyClient" /> is resolved from DI by default, so the application decides the vault and the
/// credential (<c>new KeyClient(vaultUri, new DefaultAzureCredential())</c>). Pass a <c>clientFactory</c> to use a
/// client this registration owns instead, for example to keep a previous provider in another vault. The identity needs
/// the key's wrapKey and unwrapKey permissions ("Key Vault Crypto User" in a vault, "Managed HSM Crypto User" in a
/// Managed HSM); it never needs to create or delete keys.
/// </para>
/// </remarks>
[PublicAPI]
public static class SetupEncryptionAzureKeyVault
{
    extension(HeadlessEncryptionSetupBuilder setup)
    {
        /// <summary>
        /// Wraps data keys with a Key Vault RSA key, binding <see cref="AzureKeyVaultKeyEncryptionKeyOptions" /> from
        /// the canonical <see cref="AzureKeyVaultKeyEncryptionKeyOptions.SectionPath" />
        /// (<c>Headless:Encryption:AzureKeyVault</c>) configuration section and resolving <see cref="KeyClient" /> from
        /// DI.
        /// </summary>
        /// <returns>The builder, to allow chaining.</returns>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVault()
        {
            setup.RegisterKeyEncryptionKeyProvider(
                _Rsa(
                    static services =>
                        services.Configure<
                            AzureKeyVaultKeyEncryptionKeyOptions,
                            AzureKeyVaultKeyEncryptionKeyOptionsValidator
                        >(AzureKeyVaultKeyEncryptionKeyOptions.SectionPath),
                    clientFactory: null
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with a Key Vault RSA key, binding <see cref="AzureKeyVaultKeyEncryptionKeyOptions" /> from
        /// <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the options.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVault(
            IConfiguration configuration,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configuration);

            setup.RegisterKeyEncryptionKeyProvider(
                _Rsa(
                    services =>
                        services.Configure<
                            AzureKeyVaultKeyEncryptionKeyOptions,
                            AzureKeyVaultKeyEncryptionKeyOptionsValidator
                        >(configuration),
                    clientFactory
                )
            );

            return setup;
        }

        /// <summary>Wraps data keys with a Key Vault RSA key, configured by <paramref name="configure" />.</summary>
        /// <param name="configure">Delegate that configures the options.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVault(
            Action<AzureKeyVaultKeyEncryptionKeyOptions> configure,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterKeyEncryptionKeyProvider(
                _Rsa(
                    services =>
                        services.Configure<
                            AzureKeyVaultKeyEncryptionKeyOptions,
                            AzureKeyVaultKeyEncryptionKeyOptionsValidator
                        >(configure),
                    clientFactory
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with a Key Vault RSA key, configured by <paramref name="configure" /> with access to the
        /// application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the options with service resolution.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVault(
            Action<AzureKeyVaultKeyEncryptionKeyOptions, IServiceProvider> configure,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterKeyEncryptionKeyProvider(
                _Rsa(
                    services =>
                        services.Configure<
                            AzureKeyVaultKeyEncryptionKeyOptions,
                            AzureKeyVaultKeyEncryptionKeyOptionsValidator
                        >(configure),
                    clientFactory
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with an AES-256 key in a Key Vault Premium vault or a Managed HSM, binding
        /// <see cref="AzureKeyVaultAesKeyOptions" /> from the canonical
        /// <see cref="AzureKeyVaultAesKeyOptions.SectionPath" /> (<c>Headless:Encryption:AzureKeyVaultAes</c>)
        /// configuration section and resolving <see cref="KeyClient" /> from DI.
        /// </summary>
        /// <returns>The builder, to allow chaining.</returns>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVaultAesKey()
        {
            setup.RegisterKeyEncryptionKeyProvider(
                _Aes(
                    static services =>
                        services.Configure<AzureKeyVaultAesKeyOptions, AzureKeyVaultAesKeyOptionsValidator>(
                            AzureKeyVaultAesKeyOptions.SectionPath
                        ),
                    clientFactory: null
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with an AES-256 key in a Key Vault Premium vault or a Managed HSM, binding
        /// <see cref="AzureKeyVaultAesKeyOptions" /> from <paramref name="configuration" />.
        /// </summary>
        /// <param name="configuration">The configuration section bound to the options.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configuration" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVaultAesKey(
            IConfiguration configuration,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configuration);

            setup.RegisterKeyEncryptionKeyProvider(
                _Aes(
                    services =>
                        services.Configure<AzureKeyVaultAesKeyOptions, AzureKeyVaultAesKeyOptionsValidator>(
                            configuration
                        ),
                    clientFactory
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with an AES-256 key in a Key Vault Premium vault or a Managed HSM, configured by
        /// <paramref name="configure" />.
        /// </summary>
        /// <param name="configure">Delegate that configures the options.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVaultAesKey(
            Action<AzureKeyVaultAesKeyOptions> configure,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterKeyEncryptionKeyProvider(
                _Aes(
                    services =>
                        services.Configure<AzureKeyVaultAesKeyOptions, AzureKeyVaultAesKeyOptionsValidator>(configure),
                    clientFactory
                )
            );

            return setup;
        }

        /// <summary>
        /// Wraps data keys with an AES-256 key in a Key Vault Premium vault or a Managed HSM, configured by
        /// <paramref name="configure" /> with access to the application services.
        /// </summary>
        /// <param name="configure">Delegate that configures the options with service resolution.</param>
        /// <param name="clientFactory">
        /// Supplies the <see cref="KeyClient" />; <see langword="null" /> (the default) resolves it from DI.
        /// </param>
        /// <returns>The builder, to allow chaining.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
        public HeadlessEncryptionSetupBuilder UseAzureKeyVaultAesKey(
            Action<AzureKeyVaultAesKeyOptions, IServiceProvider> configure,
            Func<IServiceProvider, KeyClient>? clientFactory = null
        )
        {
            Argument.IsNotNull(configure);

            setup.RegisterKeyEncryptionKeyProvider(
                _Aes(
                    services =>
                        services.Configure<AzureKeyVaultAesKeyOptions, AzureKeyVaultAesKeyOptionsValidator>(configure),
                    clientFactory
                )
            );

            return setup;
        }
    }

    private static KeyVaultProviderExtension<AzureKeyVaultKeyEncryptionKeyOptions> _Rsa(
        Action<IServiceCollection> configureOptions,
        Func<IServiceProvider, KeyClient>? clientFactory
    ) => new(configureOptions, static o => o.KeyName, AzureKeyVaultWrapScheme.Rsa, clientFactory);

    private static KeyVaultProviderExtension<AzureKeyVaultAesKeyOptions> _Aes(
        Action<IServiceCollection> configureOptions,
        Func<IServiceProvider, KeyClient>? clientFactory
    ) => new(configureOptions, static o => o.KeyName, AzureKeyVaultWrapScheme.Aes, clientFactory);

    private sealed class KeyVaultProviderExtension<TOptions>(
        Action<IServiceCollection> configureOptions,
        Func<TOptions, string> keyName,
        AzureKeyVaultWrapScheme scheme,
        Func<IServiceProvider, KeyClient>? clientFactory
    ) : IEncryptionProviderOptionsExtension
        where TOptions : class
    {
        public void AddServices(IServiceCollection services)
        {
            configureOptions(services);

            services.TryAddSingleton<IKeyEncryptionKeyProvider>(sp => new AzureKeyVaultKeyEncryptionKeyProvider(
                clientFactory?.Invoke(sp) ?? sp.GetRequiredService<KeyClient>(),
                keyName(sp.GetRequiredService<IOptions<TOptions>>().Value),
                scheme
            ));
        }
    }
}
