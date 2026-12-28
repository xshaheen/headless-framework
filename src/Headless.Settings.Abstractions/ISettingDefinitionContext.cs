// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>Provides access to the setting definition registry during the definition phase.</summary>
public interface ISettingDefinitionContext
{
    /// <summary>Returns the setting definition with the given name, or <see langword="null"/> if not found.</summary>
    /// <param name="name">The unique name of the setting.</param>
    /// <returns>The registered <see cref="SettingDefinition"/>, or <see langword="null"/> if not present.</returns>
    SettingDefinition? GetOrDefault(string name);

    /// <summary>Returns all setting definitions registered so far.</summary>
    /// <returns>A read-only list of all <see cref="SettingDefinition"/> instances registered in this context.</returns>
    IReadOnlyList<SettingDefinition> GetAll();

    /// <summary>Defines a setting.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="setting">The key, which gives the definition its name and its scope.</param>
    /// <param name="defaultValue">
    /// The value a read returns when no level holds one. Only a nullable <typeparamref name="T"/> can have none.
    /// </param>
    /// <param name="options">The optional metadata.</param>
    /// <returns>The registered <see cref="SettingDefinition"/>, for further changes such as <see cref="SettingDefinition.Providers"/>.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="setting"/> is <see langword="null"/>.</exception>
    SettingDefinition Add<T>(Setting<T> setting, T defaultValue, SettingDefinitionCreateOptions? options = null);
}
