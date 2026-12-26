// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>Specifies the optional metadata of a setting definition.</summary>
[PublicAPI]
public sealed class SettingDefinitionCreateOptions
{
    /// <summary>Gets the optional display name. When omitted, the setting's name is used.</summary>
    public string? DisplayName { get; init; }

    /// <summary>Gets the optional setting description.</summary>
    public string? Description { get; init; }

    /// <summary>Gets whether clients may read the setting value. The default is <see langword="false"/>.</summary>
    public bool IsVisibleToClients { get; init; }

    /// <summary>Gets whether the setting falls back through the provider chain. The default is <see langword="true"/>.</summary>
    public bool IsInherited { get; init; } = true;

    /// <summary>Gets whether the setting is stored encrypted. The default is <see langword="false"/>.</summary>
    public bool IsEncrypted { get; init; }
}
