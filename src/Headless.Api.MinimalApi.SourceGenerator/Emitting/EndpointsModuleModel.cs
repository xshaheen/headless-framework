// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api.MinimalApi.SourceGenerator.Parsing;
using Headless.SourceGenerators;

namespace Headless.Api.MinimalApi.SourceGenerator.Emitting;

/// <summary>Everything the generated module is written from.</summary>
internal sealed record EndpointsModuleModel(string AssemblyName, EquatableArray<string> GroupTypeNames)
{
    /// <summary>
    /// Keeps the groups generated code can map, once each and in ordinal name order, so the output does not depend on
    /// file order or on how many parts of a partial type name the interface.
    /// </summary>
    public static EndpointsModuleModel Create(string assemblyName, IEnumerable<EndpointGroupModel> groups) =>
        new(
            assemblyName,
            groups
                .Where(group => group.Diagnostic is null)
                .Select(group => group.TypeName)
                .Distinct(StringComparer.Ordinal)
                .OrderBy(typeName => typeName, StringComparer.Ordinal)
                .ToEquatableArray()
        );
}
