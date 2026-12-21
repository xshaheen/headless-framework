// Copyright (c) Mahmoud Shaheen. All rights reserved.

#nullable enable

namespace Headless.ConfigurationSchema;

/// <summary>
/// Declares a configuration options type bound under a canonical section path so build tooling can
/// generate and verify <c>ConfigurationSchema.json</c> for IDE and agent completion.
/// </summary>
[global::System.AttributeUsage(global::System.AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class ConfigurationSchemaAttribute(string path, global::System.Type type) : global::System.Attribute
{
    /// <summary>
    /// Gets the colon-delimited configuration section path (for example <c>Headless:Emails:Mailkit</c>).
    /// </summary>
    public string Path { get; } = path;

    /// <summary>
    /// Gets the options CLR type bound to <see cref="Path"/>.
    /// </summary>
    public global::System.Type Type { get; } = type;

    /// <summary>
    /// Gets or sets optional relative colon-delimited property paths to omit from the generated schema
    /// (for example runtime-only properties such as <c>ConnectionMultiplexer</c>).
    /// </summary>
    public string[]? ExclusionPaths { get; init; }

    /// <summary>
    /// Gets or sets a value indicating whether named child sub-sections (for example
    /// <c>Headless:Emails:Mailkit:{name}</c>) are allowed alongside the default section properties.
    /// </summary>
    public bool AllowNamedSections { get; init; }
}
