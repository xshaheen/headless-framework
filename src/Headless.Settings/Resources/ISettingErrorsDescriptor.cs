// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Settings.Resources;

/// <summary>Describes localised error descriptors for settings management failures.</summary>
public interface ISettingErrorsDescriptor
{
    /// <summary>Returns an error descriptor for a setting that is not defined.</summary>
    /// <param name="settingName">The name of the undefined setting.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor NotDefined(string settingName);

    /// <summary>Returns an error descriptor when a requested setting value provider is not registered.</summary>
    /// <param name="providerName">The name of the missing provider.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor ProviderNotFound(string providerName);

    /// <summary>Returns an error descriptor when a setting value provider does not support write operations.</summary>
    /// <param name="providerKey">The key identifying the read-only provider.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor ProviderIsReadonly(string providerKey);

    /// <summary>Returns an error descriptor when the current user is not available in the current scope.</summary>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor CurrentUserNotAvailable();

    /// <summary>Returns an error descriptor when the current tenant is not available in the current scope.</summary>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor CurrentTenantNotAvailable();

    /// <summary>Returns an error descriptor when decryption of an encrypted setting value fails.</summary>
    /// <param name="settingName">The name of the setting whose value could not be decrypted.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    ErrorDescriptor DecryptionFailed(string settingName);

    /// <summary>
    /// Returns an error descriptor when a write names a provider that the setting's
    /// <see cref="Headless.Settings.SettingDefinition.Providers"/> list does not include.
    /// </summary>
    /// <param name="settingName">The name of the setting.</param>
    /// <param name="providerName">The name of the provider the setting does not allow.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ErrorDescriptor ProviderNotAllowed(string settingName, string providerName) =>
        DefaultSettingErrorsDescriptor.CreateProviderNotAllowed(settingName, providerName);

    /// <summary>
    /// Returns an error descriptor when a write puts a value at a level narrower than the setting's
    /// <see cref="Headless.Settings.SettingDefinition.Scope"/>.
    /// </summary>
    /// <param name="settingName">The name of the setting.</param>
    /// <param name="settingScope">The narrowest level the setting allows.</param>
    /// <param name="providerScope">The level of the provider the write named.</param>
    /// <returns>An <see cref="ErrorDescriptor"/> describing the error.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ErrorDescriptor ScopeNotAllowed(string settingName, SettingScope settingScope, SettingScope providerScope) =>
        DefaultSettingErrorsDescriptor.CreateScopeNotAllowed(settingName, settingScope, providerScope);

    /// <summary>
    /// Returns the error for a versioned write whose settings changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The provider name of the scope the write targeted.</param>
    /// <returns>An error with the code <c>g:setting_version_mismatch</c>.</returns>
    ErrorDescriptor VersionMismatch(string providerName) =>
        DefaultSettingErrorsDescriptor.CreateVersionMismatch(providerName);
}

/// <summary>Default implementation of <see cref="ISettingErrorsDescriptor"/> using built-in message resources.</summary>
internal sealed class DefaultSettingErrorsDescriptor : ISettingErrorsDescriptor
{
    /// <inheritdoc/>
    public ErrorDescriptor NotDefined(string settingName) =>
        SettingErrors.SettingNotDefined(settingName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ErrorDescriptor ProviderNotFound(string providerName) =>
        SettingErrors.SettingProviderNotFound(providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ErrorDescriptor ProviderIsReadonly(string providerKey) =>
        SettingErrors.SettingProviderReadonly(providerKey, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ErrorDescriptor CurrentUserNotAvailable() => SettingErrors.SettingUserNotAvailable();

    /// <inheritdoc/>
    public ErrorDescriptor CurrentTenantNotAvailable() => SettingErrors.SettingTenantNotAvailable();

    /// <inheritdoc/>
    public ErrorDescriptor ProviderNotAllowed(string settingName, string providerName) =>
        CreateProviderNotAllowed(settingName, providerName);

    internal static ErrorDescriptor CreateProviderNotAllowed(string settingName, string providerName) =>
        SettingErrors.SettingProviderNotAllowed(settingName, providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ErrorDescriptor ScopeNotAllowed(string settingName, SettingScope settingScope, SettingScope providerScope) =>
        CreateScopeNotAllowed(settingName, settingScope, providerScope);

    internal static ErrorDescriptor CreateScopeNotAllowed(
        string settingName,
        SettingScope settingScope,
        SettingScope providerScope
    ) =>
        SettingErrors.SettingScopeNotAllowed(
            settingName,
            settingScope.ToString(),
            providerScope.ToString(),
            formatCulture: CultureInfo.InvariantCulture
        );

    /// <inheritdoc/>
    public ErrorDescriptor VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ErrorDescriptor CreateVersionMismatch(string providerName) =>
        SettingErrors.SettingVersionMismatch().WithParam("providerName", providerName);

    /// <inheritdoc/>
    public ErrorDescriptor DecryptionFailed(string settingName) =>
        SettingErrors.SettingDecryptionFailed(settingName, formatCulture: CultureInfo.InvariantCulture);
}
