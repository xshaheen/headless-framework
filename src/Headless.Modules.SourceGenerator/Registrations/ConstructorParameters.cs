// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.CodeAnalysis;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>Reads what the container has to supply to construct a class.</summary>
internal static class ConstructorParameters
{
    /// <summary>The constructors the container may call.</summary>
    public static IEnumerable<IMethodSymbol> PublicConstructorsOf(INamedTypeSymbol type) =>
        type.InstanceConstructors.Where(constructor => constructor.DeclaredAccessibility == Accessibility.Public);

    /// <summary>
    /// Says why the container can construct <paramref name="type"/> with none of its constructors, or returns
    /// <see langword="null"/>. It answers only for what no registration could change.
    /// </summary>
    public static string? WhyNeverConstructed(INamedTypeSymbol type)
    {
        IParameterSymbol? refused = null;
        var hasConstructor = false;

        foreach (var constructor in PublicConstructorsOf(type))
        {
            hasConstructor = true;

            if (constructor.Parameters.FirstOrDefault(_IsNeverSupplied) is not { } parameter)
            {
                return null;
            }

            refused = parameter;
        }

        return hasConstructor
            ? $"its constructor takes '{refused!.Type.ToDisplayString()}', which is a value and not a service"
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

    public static bool IsKeyed(IParameterSymbol parameter) =>
        parameter
            .GetAttributes()
            .Any(attribute =>
                attribute.AttributeClass is { Name: "FromKeyedServicesAttribute" or "ServiceKeyAttribute" }
            );

    // A default value is what the container passes when it holds no service of the type.
    private static bool _IsNeverSupplied(IParameterSymbol parameter) =>
        IsValue(parameter.Type) && !parameter.HasExplicitDefaultValue && !IsKeyed(parameter);
}
