// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Modules.Generator.Registrations;
using Microsoft.CodeAnalysis;

namespace Headless.Modules.Generator.Validators;

/// <summary>One type that a class validates, through its own interface list or a base class.</summary>
/// <param name="ClassName">The class's metadata name.</param>
/// <param name="TypeName">Its fully qualified name.</param>
/// <param name="ValidatedTypeName">The validated type's fully qualified name.</param>
/// <param name="IsSingleton">Whether no constructor takes anything, so one object serves the whole application.</param>
/// <param name="Problem">Why the module cannot register it, for a class that a request needs.</param>
/// <param name="Bases">The base classes of its project, which need no registration of their own.</param>
/// <param name="Location">Where the class is declared, only with a problem, so that moving a valid class changes nothing.</param>
internal sealed record Validator(
    string ClassName,
    string TypeName,
    string ValidatedTypeName,
    bool IsSingleton,
    string? Problem,
    EquatableArray<string> Bases,
    LocationInfo? Location
) : RoleModel
{
    /// <summary>The metadata name of what a validator is registered for.</summary>
    public const string Contract = "FluentValidation.IValidator`1";

    /// <summary>
    /// Reads one validator interface of a class. An abstract or generic class is a base. A class that the module cannot
    /// register is left out too, unless it validates a request: it is the validator of a part of something, and the
    /// validator of the whole makes it.
    /// </summary>
    public static Validator? Parse(RoleCandidate candidate, CancellationToken _)
    {
        var compilation = candidate.Compilation;
        var type = candidate.Type;
        var validated = candidate.Interface.TypeArguments[0];

        if (type.IsAbstract || type.IsValueType || type.IsGenericType)
        {
            return null;
        }

        // Its handler is in this project too, and HA005 reports the request there. Once is enough for one mistake.
        if (_IsHidden(compilation, validated))
        {
            return null;
        }

        var problem = _Wraps(candidate.Constructors, candidate.Interface)
            ? "it takes another validator of the same type, and both would run"
            : _ProblemOf(compilation, type, candidate.Constructors);

        // Nothing but the module can run the validator of a request, so a request without it is one nobody validates.
        // Any other class is validated by whoever makes the validator.
        if (problem is not null && !_IsRequest(validated))
        {
            return null;
        }

        return new Validator(
            ClassNames.MetadataNameOf(type),
            RoleTypeNames.Of(type),
            RoleTypeNames.Of(validated),
            candidate.Constructors.Public.All(constructor => constructor.Parameters.IsEmpty),
            problem,
            RoleTypeNames.OwnBasesOf(type).ToEquatableArray(),
            problem is null ? null : LocationInfo.From(candidate.Location)
        );
    }

    private static string? _ProblemOf(Compilation compilation, INamedTypeSymbol type, ClassConstructors constructors) =>
        _IsHidden(compilation, type)
            ? $"generated code cannot name '{RoleTypeNames.InaccessiblePartOf(compilation, type).ToDisplayString()}'"
            : constructors.WhyNeverConstructed();

    // A type that does not resolve yet is not inaccessible: the generated call names it, and compiles or fails.
    private static bool _IsHidden(Compilation compilation, ITypeSymbol type) =>
        !GeneratedCodeAccessibility.IsAccessible(compilation, type) && !UnresolvedDependency.HasErrorType(type);

    // A decorator takes the contract or the class behind it, and a composite takes all of them.
    private static bool _Wraps(ClassConstructors constructors, INamedTypeSymbol contract) =>
        constructors
            .All.SelectMany(constructor => constructor.Parameters)
            .Any(parameter =>
                _Is(parameter.Type, contract)
                || parameter.Type switch
                {
                    IArrayTypeSymbol array => _Is(array.ElementType, contract),
                    INamedTypeSymbol named => named.TypeArguments.Any(argument => _Is(argument, contract)),
                    _ => false,
                }
            );

    private static bool _Is(ITypeSymbol type, INamedTypeSymbol contract) =>
        SymbolEqualityComparer.Default.Equals(type, contract)
        || type.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default);

    private static bool _IsRequest(ITypeSymbol type) =>
        type.AllInterfaces.Any(contract =>
            contract is { Name: "IBaseRequest", ContainingType: null }
            && string.Equals(
                contract.ContainingNamespace.ToDisplayString(),
                "Headless.Mediator",
                StringComparison.Ordinal
            )
        );
}
