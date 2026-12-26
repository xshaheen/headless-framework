// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Modules.SourceGenerator;

/// <summary>What the project asks for with the MSBuild property <c>GenerateHeadlessAppModule</c>.</summary>
/// <param name="IsActive">
/// Whether the generator runs. A project without a module still states what it adds, sends, and handles by hand, because
/// the build of its host would report wrong errors without that.
/// </param>
/// <param name="IsEnabled">Whether the project gets a module, and the rules about what it registers.</param>
/// <param name="IsInternal">Whether only the project itself can name its module.</param>
/// <param name="UnknownValue">The value that means nothing, or <see langword="null"/>.</param>
internal sealed record ModuleRequest(bool IsActive, bool IsEnabled, bool IsInternal, string? UnknownValue)
{
    private const string _Property = "build_property.GenerateHeadlessAppModule";

    // The .NET SDK and the test frameworks set the first one, and a project on Microsoft.Testing.Platform the second.
    private static readonly string[] _TestProjectProperties =
    [
        "build_property.IsTestProject",
        "build_property.IsTestingPlatformApplication",
    ];

    /// <summary>Whether the project is a test project. One adds the modules it tests, and never all of them.</summary>
    public bool IsTestProject { get; init; }

    /// <summary>The rule about the value of the property, or <see langword="null"/> when the value is known.</summary>
    public DiagnosticInfo? Diagnostic =>
        UnknownValue is null
            ? null
            : DiagnosticInfo.Create(DiagnosticDescriptors.UnknownModuleRequest, location: null, UnknownValue);

    public static ModuleRequest Read(AnalyzerConfigOptions options)
    {
        var value = options.TryGetValue(_Property, out var text) ? text.Trim() : "";
        var request = value.ToUpperInvariant() switch
        {
            "" => new ModuleRequest(IsActive: false, IsEnabled: false, IsInternal: false, UnknownValue: null),
            "FALSE" => new(IsActive: true, IsEnabled: false, IsInternal: false, UnknownValue: null),
            "TRUE" => new(IsActive: true, IsEnabled: true, IsInternal: false, UnknownValue: null),
            "INTERNAL" => new(IsActive: true, IsEnabled: true, IsInternal: true, UnknownValue: null),
            // The project still gets its module, so the wrong value is the only error of the build.
            _ => new(IsActive: true, IsEnabled: true, IsInternal: false, value),
        };

        return request with
        {
            IsTestProject = _TestProjectProperties.Any(property => _IsTrue(options, property)),
        };
    }

    private static bool _IsTrue(AnalyzerConfigOptions options, string property) =>
        options.TryGetValue(property, out var value) && bool.TryParse(value, out var isTrue) && isTrue;
}
