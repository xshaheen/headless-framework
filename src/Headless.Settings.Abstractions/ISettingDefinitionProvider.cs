// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Settings;

/// <summary>Defines settings. The module generated for the project registers the class.</summary>
public interface ISettingDefinitionProvider
{
    /// <summary>Registers setting definitions into the supplied <paramref name="context"/>.</summary>
    /// <param name="context">The context used to add or inspect setting definitions.</param>
    void Define(ISettingDefinitionContext context);
}
