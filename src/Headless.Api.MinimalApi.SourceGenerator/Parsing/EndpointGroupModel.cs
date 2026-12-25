// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;

namespace Headless.Api.MinimalApi.SourceGenerator.Parsing;

/// <summary>One type declaration that names <c>IEndpointGroup</c> in its base list.</summary>
/// <param name="TypeName">The type's fully qualified name.</param>
/// <param name="Diagnostic">Why generated code cannot map the type, or <see langword="null"/> when it can.</param>
internal sealed record EndpointGroupModel(string TypeName, DiagnosticInfo? Diagnostic);
