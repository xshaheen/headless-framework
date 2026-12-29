// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Runtime.CompilerServices;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator;

/// <summary>
/// Finds the types that implement a role interface, in one pass for every section. A type is found through all the
/// interfaces it implements, so one that inherits its role from a base type is found too.
/// </summary>
/// <remarks>
/// Only a type with a base list can have a role, so no other type is bound. Matching compares names against a table, so
/// a section whose package the project does not reference costs a failed lookup per interface.
/// </remarks>
internal sealed class RoleScan(IEnumerable<RoleInterface> interfaces)
{
    private readonly ILookup<string, RoleInterface> _interfaces = interfaces.ToLookup(
        role => role.MetadataName,
        StringComparer.Ordinal
    );

    // 1 once a run has taken the compilation. The table holds a compilation only as long as something else does.
    private readonly ConditionalWeakTable<Compilation, StrongBox<int>> _prepared = new();

    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is TypeDeclarationSyntax { BaseList: not null };

    public RoleClass? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;
        if (context.SemanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol type)
        {
            return null;
        }

        _Prepare(context.SemanticModel.Compilation, cancellationToken);

        List<RoleModel>? roles = null;
        var constructors = new ClassConstructors(type, context.SemanticModel.Compilation, cancellationToken);
        var isConstructed = false;

        foreach (var implemented in type.AllInterfaces)
        {
            foreach (var role in _interfaces[implemented.MetadataName])
            {
                if (!_IsIn(implemented, role.Namespace) || !_IsReadHere(type, declaration, cancellationToken))
                {
                    continue;
                }

                var candidate = new RoleCandidate(
                    type,
                    implemented,
                    constructors,
                    declaration.Identifier.GetLocation()
                );
                if (role.Parse(candidate, cancellationToken) is { } model)
                {
                    (roles ??= []).Add(model);
                    isConstructed |= role.IsConstructed;
                }
            }
        }

        return roles is null
            ? null
            : new RoleClass(
                roles.ToEquatableArray(),
                isConstructed ? UnresolvedDependency.Find(type, constructors, cancellationToken) : null
            );
    }

    /// <summary>
    /// Lets the compiler find the interfaces of every type at once, on several threads. It keeps them, and a cold compiler
    /// spends most of this scan on finding them one type after the other.
    /// </summary>
    private void _Prepare(Compilation compilation, CancellationToken cancellationToken)
    {
        // The option says whether the compiler itself may use several threads.
        if (!compilation.Options.ConcurrentBuild)
        {
            return;
        }

        var isTaken = _prepared.GetOrCreateValue(compilation);

        // An editor can run two passes over one compilation. The second one starts no threads of its own and does not
        // wait, because both read what the compiler has kept so far.
        if (Interlocked.CompareExchange(ref isTaken.Value, 1, 0) != 0)
        {
            return;
        }

        try
        {
            Parallel.ForEach(
                _TypesOf(compilation.SourceModule.GlobalNamespace),
                new ParallelOptions { CancellationToken = cancellationToken },
                static type => _ = type.AllInterfaces
            );
        }
        catch (OperationCanceledException)
        {
            Volatile.Write(ref isTaken.Value, 0);

            throw;
        }
    }

    private static IEnumerable<INamedTypeSymbol> _TypesOf(INamespaceSymbol @namespace) =>
        @namespace.GetTypeMembers().Concat(@namespace.GetNamespaceMembers().SelectMany(_TypesOf));

    // Several parts of a partial type can have a base list, and the type is still one declaration.
    private static bool _IsReadHere(
        INamedTypeSymbol type,
        TypeDeclarationSyntax declaration,
        CancellationToken cancellationToken
    ) =>
        type.DeclaringSyntaxReferences.Length == 1
        || type.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellationToken))
            .First(part => IsCandidate(part, cancellationToken)) == declaration;

    private static bool _IsIn(INamedTypeSymbol type, string @namespace) =>
        type.ContainingType is null
        && string.Equals(type.ContainingNamespace.ToDisplayString(), @namespace, StringComparison.Ordinal);
}
