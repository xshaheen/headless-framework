// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>Names the types that the facts of the references hold, for one read of all of them.</summary>
/// <remarks>
/// Two projects may each declare a public type of one name. The host can name neither, or only the one it declares
/// itself, so each of the others keeps its assembly like a type that is out of reach.
/// </remarks>
internal sealed class HostTypeNames(Compilation compilation)
{
    private readonly Dictionary<ISymbol, string> _names = [with(SymbolEqualityComparer.Default)];
    private readonly HashSet<string> _taken = [with(StringComparer.Ordinal)];
    private readonly HashSet<string> _shared = [with(StringComparer.Ordinal)];

    /// <summary>
    /// Whether two types share a name. The first one was read before the second came, so the references need another read.
    /// </summary>
    public bool HasShared => _shared.Count > 0;

    public HostType Of(ITypeSymbol type) =>
        new(
            TypeNameText.Display(RoleTypeNames.Of(type)),
            (HostType.UnreachablePartOf(type, compilation) ?? HostType.PartsOf(type).FirstOrDefault(_IsShared))
                is { } part
                ? part.ContainingAssembly?.Name ?? ""
                : null
        );

    private bool _IsShared(ITypeSymbol part)
    {
        var definition = part.OriginalDefinition;

        if (!_names.TryGetValue(definition, out var name))
        {
            name = _NameOf(definition);
            _names.Add(definition, name);

            if (!_taken.Add(name) || _IsDeclaredByHost(definition, name))
            {
                _shared.Add(name);
            }
        }

        return _shared.Contains(name);
    }

    // The names come first, because the search walks every declaration of the host.
    private bool _IsDeclaredByHost(ISymbol definition, string name) =>
        compilation.Assembly.TypeNames.Contains(definition.Name)
        && compilation
            .GetSymbolsWithName(definition.Name, SymbolFilter.Type)
            .OfType<INamedTypeSymbol>()
            .Any(own => !own.IsFileLocal && string.Equals(_NameOf(own), name, StringComparison.Ordinal));

    // Two projects may name the type parameters of one generic type differently.
    private static string _NameOf(ITypeSymbol definition) =>
        RoleTypeNames.Of(
            definition is INamedTypeSymbol { IsGenericType: true } generic
                ? generic.ConstructUnboundGenericType()
                : definition
        );
}
