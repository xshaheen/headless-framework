// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Modules.SourceGenerator;

/// <summary>What the project asks for with the MSBuild property <c>GenerateHeadlessAppModule</c>.</summary>
/// <param name="IsEnabled">Whether the project gets a module, and the rules about what it registers.</param>
/// <param name="IsInternal">Whether only the project itself can name its module.</param>
/// <param name="UnknownValue">The value that means nothing, or <see langword="null"/>.</param>
internal readonly record struct ModuleRequest(bool IsEnabled, bool IsInternal, string? UnknownValue)
{
    private const string _Property = "build_property.GenerateHeadlessAppModule";

    /// <summary>The rule about the value of the property, or <see langword="null"/> when the value is known.</summary>
    public DiagnosticInfo? Diagnostic =>
        UnknownValue is null
            ? null
            : DiagnosticInfo.Create(DiagnosticDescriptors.UnknownModuleRequest, location: null, UnknownValue);

    public static ModuleRequest Read(AnalyzerConfigOptions options)
    {
        var value = options.TryGetValue(_Property, out var text) ? text.Trim() : "";

        return value.ToUpperInvariant() switch
        {
            "" or "FALSE" => default,
            "TRUE" => new(IsEnabled: true, IsInternal: false, UnknownValue: null),
            "INTERNAL" => new(IsEnabled: true, IsInternal: true, UnknownValue: null),
            // The project still gets its module, so the wrong value is the only error of the build.
            _ => new(IsEnabled: true, IsInternal: false, value),
        };
    }
}
