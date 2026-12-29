// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Serializer;

namespace Headless.Settings;

/// <summary>Default implementation of <see cref="ISettingDefinitionContext"/> backed by an in-memory dictionary.</summary>
internal sealed class SettingDefinitionContext(
    Dictionary<string, SettingDefinition> settings,
    JsonSerializerOptions storageJsonOptions
) : ISettingDefinitionContext
{
    /// <inheritdoc/>
    public SettingDefinition? GetOrDefault(string name)
    {
        return settings.GetOrDefault(name);
    }

    /// <inheritdoc/>
    public IReadOnlyList<SettingDefinition> GetAll()
    {
        return settings.Values.ToImmutableList();
    }

    /// <inheritdoc/>
    public SettingDefinition Add<T>(Setting<T> setting, T defaultValue, SettingDefinitionCreateOptions? options = null)
    {
        Argument.IsNotNull(setting);
        options ??= new();

        var definition = new SettingDefinition(
            setting.Name,
            StoredValueText.Write(defaultValue, storageJsonOptions),
            options.DisplayName,
            options.Description,
            options.IsVisibleToClients,
            options.IsInherited,
            options.IsEncrypted,
            setting.Scope
        );

        settings[definition.Name] = definition;

        return definition;
    }
}
