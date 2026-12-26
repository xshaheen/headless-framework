// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Settings.Resources;

/// <summary>Describes localised errors for settings management failures.</summary>
public interface ISettingErrorsDescriptor
{
    /// <summary>Returns the error for a setting that is not defined.</summary>
    /// <param name="settingName">The name of the undefined setting.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError NotDefined(string settingName);

    /// <summary>Returns the error when a requested setting value provider is not registered.</summary>
    /// <param name="providerName">The name of the missing provider.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError ProviderNotFound(string providerName);

    /// <summary>Returns the error when a setting value provider does not support write operations.</summary>
    /// <param name="providerKey">The key identifying the read-only provider.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError ProviderIsReadonly(string providerKey);

    /// <summary>Returns the error when the current user is not available in the current scope.</summary>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError CurrentUserNotAvailable();

    /// <summary>Returns the error when the current tenant is not available in the current scope.</summary>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError CurrentTenantNotAvailable();

    /// <summary>Returns the error when decryption of an encrypted setting value fails.</summary>
    /// <param name="settingName">The name of the setting whose value could not be decrypted.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    ConflictError DecryptionFailed(string settingName);

    /// <summary>
    /// Returns the error when a write names a provider that the setting's
    /// <see cref="Headless.Settings.SettingDefinition.Providers"/> list does not include.
    /// </summary>
    /// <param name="settingName">The name of the setting.</param>
    /// <param name="providerName">The name of the provider the setting does not allow.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ConflictError ProviderNotAllowed(string settingName, string providerName) =>
        DefaultSettingErrorsDescriptor.CreateProviderNotAllowed(settingName, providerName);

    /// <summary>
    /// Returns the error when a write puts a value at a level narrower than the setting's
    /// <see cref="Headless.Settings.SettingDefinition.Scope"/>.
    /// </summary>
    /// <param name="settingName">The name of the setting.</param>
    /// <param name="settingScope">The narrowest level the setting allows.</param>
    /// <param name="providerScope">The level of the provider the write named.</param>
    /// <returns>The error, which answers HTTP 409.</returns>
    /// <remarks>A default member, so an existing implementation keeps compiling and returns the built-in message.</remarks>
    ConflictError ScopeNotAllowed(string settingName, SettingScope settingScope, SettingScope providerScope) =>
        DefaultSettingErrorsDescriptor.CreateScopeNotAllowed(settingName, settingScope, providerScope);

    /// <summary>
    /// Returns the error for a versioned write whose settings changed after the caller read their version.
    /// </summary>
    /// <param name="providerName">The provider name of the scope the write targeted.</param>
    /// <returns>An error with the code <c>g:setting_version_mismatch</c>.</returns>
    ConflictError VersionMismatch(string providerName) =>
        DefaultSettingErrorsDescriptor.CreateVersionMismatch(providerName);
}

/// <summary>Default implementation of <see cref="ISettingErrorsDescriptor"/> using built-in message resources.</summary>
internal sealed class DefaultSettingErrorsDescriptor : ISettingErrorsDescriptor
{
    /// <inheritdoc/>
    public ConflictError NotDefined(string settingName) =>
        SettingErrors.SettingNotDefined(settingName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ProviderNotFound(string providerName) =>
        SettingErrors.SettingProviderNotFound(providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ProviderIsReadonly(string providerKey) =>
        SettingErrors.SettingProviderReadonly(providerKey, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError CurrentUserNotAvailable() => SettingErrors.SettingUserNotAvailable();

    /// <inheritdoc/>
    public ConflictError CurrentTenantNotAvailable() => SettingErrors.SettingTenantNotAvailable();

    /// <inheritdoc/>
    public ConflictError ProviderNotAllowed(string settingName, string providerName) =>
        CreateProviderNotAllowed(settingName, providerName);

    internal static ConflictError CreateProviderNotAllowed(string settingName, string providerName) =>
        SettingErrors.SettingProviderNotAllowed(settingName, providerName, formatCulture: CultureInfo.InvariantCulture);

    /// <inheritdoc/>
    public ConflictError ScopeNotAllowed(string settingName, SettingScope settingScope, SettingScope providerScope) =>
        CreateScopeNotAllowed(settingName, settingScope, providerScope);

    internal static ConflictError CreateScopeNotAllowed(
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
    public ConflictError VersionMismatch(string providerName) => CreateVersionMismatch(providerName);

    internal static ConflictError CreateVersionMismatch(string providerName) =>
        SettingErrors.SettingVersionMismatch().WithParam("providerName", providerName);

    /// <inheritdoc/>
    public ConflictError DecryptionFailed(string settingName) =>
        SettingErrors.SettingDecryptionFailed(settingName, formatCulture: CultureInfo.InvariantCulture);
}
