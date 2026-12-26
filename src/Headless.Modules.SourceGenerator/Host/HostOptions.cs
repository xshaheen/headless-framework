// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis.Diagnostics;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Reads whether a project is a test project. One adds the modules it tests, and never all of them.</summary>
internal static class HostOptions
{
    // The .NET SDK and the test frameworks set the first one, and a project on Microsoft.Testing.Platform the second.
    private static readonly string[] _Properties =
    [
        "build_property.IsTestProject",
        "build_property.IsTestingPlatformApplication",
    ];

    public static bool IsTestProject(AnalyzerConfigOptions options) =>
        _Properties.Any(property =>
            options.TryGetValue(property, out var value) && bool.TryParse(value, out var isTrue) && isTrue
        );
}
