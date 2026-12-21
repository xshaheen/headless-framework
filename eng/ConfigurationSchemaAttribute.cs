// Copyright (c) Mahmoud Shaheen. All rights reserved.

#nullable enable

namespace Headless.ConfigurationSchema;

/// <summary>
/// Internal fallback copy of <c>ConfigurationSchemaAttribute</c> for standalone MSBuild test probes
/// that do not reference <c>Headless.Hosting</c>. Headless packages use the public attribute in
/// <c>Headless.Hosting</c> so sibling <c>InternalsVisibleTo</c> pairs never hit CS0436.
/// </summary>
[global::System.AttributeUsage(
    global::System.AttributeTargets.Class | global::System.AttributeTargets.Assembly,
    AllowMultiple = true,
    Inherited = false
)]
internal sealed class ConfigurationSchemaAttribute : global::System.Attribute
{
    public ConfigurationSchemaAttribute(string path)
    {
        Path = path;
    }

    public ConfigurationSchemaAttribute(string path, global::System.Type type)
    {
        Path = path;
        Type = type;
    }

    public string Path { get; }

    public global::System.Type? Type { get; }

    public string[]? ExclusionPaths { get; init; }

    public bool AllowNamedSections { get; init; }
}
