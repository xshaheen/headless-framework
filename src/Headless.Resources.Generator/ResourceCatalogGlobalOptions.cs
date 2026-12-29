// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Resources.Generator;

/// <summary>Project-level MSBuild options read from <c>AnalyzerConfigOptionsProvider</c>.</summary>
internal sealed record ResourceCatalogGlobalOptions(
    string RootNamespace,
    string ProjectDir,
    string NeutralCulture,
    string CodeSeparator,
    string Visibility
);
