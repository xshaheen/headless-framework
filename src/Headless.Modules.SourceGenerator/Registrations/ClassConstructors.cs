// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>Reads the constructors of one class once, for every rule that asks what the container has to supply.</summary>
/// <remarks>
/// Most handlers have one primary constructor that takes services. To show any member of such a class, the compiler first
/// binds its whole body, because it looks for the parameters that the body uses. The common shape is therefore read from
/// its source, one parameter type at a time. Everything else, and everything a message could name, comes from the
/// compiler's own symbols.
/// </remarks>
internal sealed class ClassConstructors(
    INamedTypeSymbol type,
    Compilation compilation,
    CancellationToken cancellationToken
)
{
    /// <summary>Every instance constructor of the class.</summary>
    public ImmutableArray<ClassConstructor> All
    {
        get
        {
            if (field.IsDefault)
            {
                field = _ReadPlain() is { } plain
                    ? [plain]
                    : [.. type.InstanceConstructors.Select(constructor => new ClassConstructor(constructor))];
            }

            return field;
        }
    }

    /// <summary>The constructors the container may call.</summary>
    public IEnumerable<ClassConstructor> Public => All.Where(constructor => constructor.IsPublic);

    /// <summary>
    /// Says why the container can construct the class with none of its constructors, or returns <see langword="null"/>. It
    /// answers only for what no registration could change.
    /// </summary>
    public string? WhyNeverConstructed()
    {
        ITypeSymbol? refused = null;
        var hasConstructor = false;

        foreach (var constructor in Public)
        {
            hasConstructor = true;
            var isRefused = false;

            foreach (var parameter in constructor.Parameters)
            {
                if (_IsNeverSupplied(parameter))
                {
                    refused = parameter.Type;
                    isRefused = true;

                    break;
                }
            }

            if (!isRefused)
            {
                return null;
            }
        }

        return hasConstructor
            ? $"its constructor takes '{refused!.ToDisplayString()}', which is a value and not a service"
            : "it has no public constructor";
    }

    /// <summary>Whether <paramref name="type"/> is data that no container holds as a service.</summary>
    public static bool IsValue(ITypeSymbol type) =>
        type.TypeKind != TypeKind.Error
        && (
            type.IsValueType
            || type.SpecialType is SpecialType.System_String or SpecialType.System_Object
            || type.TypeKind is TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Dynamic
        );

    // A default value is what the container passes when it holds no service of the type.
    private static bool _IsNeverSupplied(ConstructorParameter parameter) =>
        IsValue(parameter.Type) && !parameter.HasDefaultValue && !parameter.IsKeyed;

    // The one constructor of a class that writes none, or writes only a primary one.
    private ClassConstructor? _ReadPlain()
    {
        if (
            type is not { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false, IsRecord: false }
            || type.DeclaringSyntaxReferences.Length != 1
            || type.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is not ClassDeclarationSyntax declaration
            || declaration.Members.Any(static member =>
                member is ConstructorDeclarationSyntax constructor
                && !constructor.Modifiers.Any(SyntaxKind.StaticKeyword)
            )
        )
        {
            return null;
        }

        if (declaration.ParameterList is not { Parameters: var written })
        {
            return new ClassConstructor([]);
        }

        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var parameters = ImmutableArray.CreateBuilder<ConstructorParameter>(written.Count);

        foreach (var parameter in written)
        {
            // An attribute can make it a keyed service. A type that may be null keeps its question mark in a message.
            if (
                parameter is not { AttributeLists.Count: 0, Type: { } parameterType }
                || parameterType.DescendantNodesAndSelf().Any(static node => node is NullableTypeSyntax)
                || SyntaxNames.BindUsable(model, parameterType)
                    is not INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Interface } bound
                || IsValue(bound)
                || UnresolvedDependency.HasErrorType(bound)
            )
            {
                return null;
            }

            parameters.Add(new ConstructorParameter(bound, parameter.Default is not null));
        }

        return new ClassConstructor(parameters.MoveToImmutable());
    }
}
