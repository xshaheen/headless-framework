// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.ConfigurationSchema;

/// <summary>
/// Declares a configuration options type bound under a canonical section path so build tooling can
/// generate and verify <c>ConfigurationSchema.json</c> for IDE and agent completion.
/// </summary>
/// <remarks>
/// Apply directly to an options class (<c>[ConfigurationSchema(SectionPath)]</c>) or at assembly level
/// (<c>[assembly: ConfigurationSchema("Headless:Feature", typeof(ExternalOptions))]</c>) when the options
/// type lives in a referenced assembly.
/// </remarks>
[PublicAPI]
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Assembly, AllowMultiple = true, Inherited = false)]
public sealed class ConfigurationSchemaAttribute : Attribute
{
    /// <summary>
    /// Initializes a class-level configuration schema declaration for the decorated options type.
    /// </summary>
    /// <param name="path">The colon-delimited configuration section path (for example <c>Headless:Emails:Mailkit</c>).</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or whitespace.</exception>
    public ConfigurationSchemaAttribute(string path)
    {
        Path = Argument.IsNotNullOrWhiteSpace(path);
    }

    /// <summary>
    /// Initializes an assembly-level configuration schema declaration for <paramref name="type"/>.
    /// </summary>
    /// <param name="path">The colon-delimited configuration section path (for example <c>Headless:Emails:Mailkit</c>).</param>
    /// <param name="type">The options CLR type bound to <paramref name="path"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="path"/> is null or whitespace.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="type"/> is <see langword="null"/>.</exception>
    public ConfigurationSchemaAttribute(string path, Type type)
    {
        Path = Argument.IsNotNullOrWhiteSpace(path);
        Type = Argument.IsNotNull(type);
    }

    /// <summary>
    /// Gets the colon-delimited configuration section path (for example <c>Headless:Emails:Mailkit</c>).
    /// </summary>
    public string Path { get; }

    /// <summary>
    /// Gets the options CLR type bound to <see cref="Path"/> when declared at assembly level, or
    /// <see langword="null"/> when declared directly on the options class.
    /// </summary>
    public Type? Type { get; }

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
