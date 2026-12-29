// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator;

/// <summary>Finds the types of the project that declare <c>Headless.Hosting.IModule</c>, and the rules about them.</summary>
/// <remarks>
/// A type declares the contract when its own base list leads to it. One that only inherits it from a base class asks for
/// nothing, and could not hold the generated explicit implementation.
/// </remarks>
internal static class ModuleDeclarationScan
{
    private const string _Contract = "IModule";
    private const string _ContractNamespace = "Headless.Hosting";

    private static readonly SymbolDisplayFormat _NamespaceFormat =
        SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is TypeDeclarationSyntax { BaseList: not null } and not InterfaceDeclarationSyntax;

    public static ModuleDeclaration? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var declaration = (TypeDeclarationSyntax)context.Node;

        if (
            context.SemanticModel.GetDeclaredSymbol(declaration, cancellationToken) is not INamedTypeSymbol type
            || !_DeclaresContract(type)
            || !_IsReadHere(type, declaration, cancellationToken)
            || _IsHandWritten(type, declaration)
        )
        {
            return null;
        }

        var target = new ModuleTarget(
            type.ContainingNamespace.IsGlobalNamespace
                ? ""
                : type.ContainingNamespace.ToDisplayString(_NamespaceFormat),
            declaration.Identifier.Text,
            type.MetadataName,
            RoleTypeNames.Of(type)
        );

        return new ModuleDeclaration(
            target,
            type.ToDisplayString(),
            LocationInfo.From(declaration.Identifier.GetLocation()),
            _ProblemOf(type, declaration)
        );
    }

    /// <summary>
    /// The module to complete, by ordinal name where several could be, so no edit of one file moves the choice to another.
    /// </summary>
    public static DeclaredModules Combine(EquatableArray<ModuleDeclaration> declarations)
    {
        if (declarations.Count == 0)
        {
            return DeclaredModules.None;
        }

        var ordered = declarations
            .Distinct()
            .OrderBy(declaration => declaration.Target.TypeName, StringComparer.Ordinal)
            .ToList();
        var diagnostics = new List<DiagnosticInfo>();
        var usable = new List<ModuleDeclaration>();

        foreach (var declaration in ordered)
        {
            if (declaration.Problem is null)
            {
                usable.Add(declaration);
            }
            else
            {
                diagnostics.Add(
                    new DiagnosticInfo(
                        DiagnosticDescriptors.UnusableModule,
                        declaration.Location,
                        new EquatableArray<string>([declaration.DisplayName, declaration.Problem])
                    )
                );
            }
        }

        diagnostics.AddRange(
            usable
                .Skip(1)
                .Select(extra => new DiagnosticInfo(
                    DiagnosticDescriptors.SecondModule,
                    extra.Location,
                    new EquatableArray<string>([extra.DisplayName, usable[0].DisplayName])
                ))
        );

        return new DeclaredModules(
            usable.Count == 0 ? null : usable[0].Target,
            usable.Skip(1).Select(declaration => declaration.Target).ToEquatableArray(),
            diagnostics.ToEquatableArray()
        );
    }

    private static bool _DeclaresContract(INamedTypeSymbol type) =>
        type.Interfaces.Any(declared => _IsContract(declared) || declared.AllInterfaces.Any(_IsContract));

    private static bool _IsContract(INamedTypeSymbol type) =>
        type is { Name: _Contract, ContainingType: null }
        && string.Equals(type.ContainingNamespace.ToDisplayString(), _ContractNamespace, StringComparison.Ordinal);

    // Several parts of a partial type can have a base list, and the type is still one declaration.
    private static bool _IsReadHere(
        INamedTypeSymbol type,
        TypeDeclarationSyntax declaration,
        CancellationToken cancellationToken
    ) =>
        type.DeclaringSyntaxReferences.Length == 1
        || type.DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellationToken))
            .First(part => IsCandidate(part, cancellationToken)) == declaration;

    /// <summary>Why the generator cannot complete the type, or <see langword="null"/>.</summary>
    private static string? _ProblemOf(INamedTypeSymbol type, TypeDeclarationSyntax declaration)
    {
        if (type.IsRecord)
        {
            return "it is a record, not a class";
        }

        if (type.TypeKind is not TypeKind.Class)
        {
            return "it is not a class";
        }

        if (type.IsStatic)
        {
            return "it is static";
        }

        if (type.IsFileLocal)
        {
            return "it is file-local";
        }

        if (type.ContainingType is not null)
        {
            return "it is nested in another type";
        }

        if (type.IsGenericType)
        {
            return "it is generic";
        }

        if (type.IsAbstract)
        {
            return "it is abstract";
        }

        if (!declaration.Modifiers.Any(SyntaxKind.PartialKeyword))
        {
            return "it is not partial";
        }

        return type.GetMembers().OfType<IMethodSymbol>().Any(_IsRegisterMethod)
            ? "it declares a 'Register' method of its own"
            : null;
    }

    // A non-partial type that writes its own Register method is a hand-written IModule, not a target for generation.
    private static bool _IsHandWritten(INamedTypeSymbol type, TypeDeclarationSyntax declaration) =>
        !declaration.Modifiers.Any(SyntaxKind.PartialKeyword)
        && type.GetMembers().OfType<IMethodSymbol>().Any(_IsRegisterMethod);

    private static bool _IsRegisterMethod(IMethodSymbol method) =>
        method.IsStatic
        && (
            method.ExplicitInterfaceImplementations.Any(implemented => _IsContract(implemented.ContainingType))
            || (
                method is { Name: "Register", Parameters.Length: 1 }
                && method.Parameters[0].Type.Name is "IServiceCollection"
            )
        );
}

/// <summary>One type that declares <c>IModule</c>.</summary>
/// <param name="Target">Where the generator writes, when it can.</param>
/// <param name="DisplayName">The name the rules show.</param>
/// <param name="Location">Where the rules report.</param>
/// <param name="Problem">Why the generator cannot complete the type, or <see langword="null"/>.</param>
internal sealed record ModuleDeclaration(
    ModuleTarget Target,
    string DisplayName,
    LocationInfo? Location,
    string? Problem
);

/// <summary>The declared class the generator completes. Contains no location, so it changes only with the declaration.</summary>
/// <param name="Namespace">The namespace as source writes it, empty for the global one.</param>
/// <param name="Name">The class name as source writes it.</param>
/// <param name="HintName">The start of the names of the generated files.</param>
/// <param name="TypeName">The fully qualified name.</param>
internal sealed record ModuleTarget(string Namespace, string Name, string HintName, string TypeName);

/// <summary>What the project declares.</summary>
/// <param name="Module">The class that gets the registrations, or <see langword="null"/> when there is none.</param>
/// <param name="Extras">
/// The further classes a rule rejects. Each still gets an empty method, so the rule is the only error of the build.
/// </param>
/// <param name="Diagnostics">The rules about the declarations.</param>
internal sealed record DeclaredModules(
    ModuleTarget? Module,
    EquatableArray<ModuleTarget> Extras,
    EquatableArray<DiagnosticInfo> Diagnostics
)
{
    public static DeclaredModules None { get; } =
        new(Module: null, EquatableArray<ModuleTarget>.Empty, EquatableArray<DiagnosticInfo>.Empty);
}
