// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>One <c>HostCheckExemptionAttribute</c> of the project.</summary>
/// <param name="Check">The ID it names.</param>
/// <param name="Subject">The type or the name it exempts.</param>
/// <param name="HasReason">Whether it says why.</param>
internal sealed record HostExemption(string Check, HostSubject Subject, bool HasReason)
{
    public const string AttributeMetadataName = "Headless.Hosting.HostCheckExemptionAttribute";

    /// <summary>Whether it exempts <paramref name="subject"/>. A type may be written as a string too.</summary>
    public bool Covers(string check, HostSubject subject) =>
        string.Equals(Check, check, StringComparison.Ordinal)
        && string.Equals(Subject.Name, subject.Name, StringComparison.Ordinal)
        && (subject.IsType || !Subject.IsType);

    public static EquatableArray<LocatedExemption> Parse(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken
    ) =>
        context
            .Attributes.Select(attribute => _Parse(attribute, context.SemanticModel.Compilation, cancellationToken))
            .OfType<LocatedExemption>()
            .ToEquatableArray();

    private static LocatedExemption? _Parse(
        AttributeData attribute,
        Compilation compilation,
        CancellationToken cancellationToken
    )
    {
        // Anything else is an error of the compiler.
        if (
            attribute.ConstructorArguments.Length != 3
            || attribute.ConstructorArguments[0].Value is not string check
            || attribute.ApplicationSyntaxReference?.GetSyntax(cancellationToken) is not AttributeSyntax syntax
        )
        {
            return null;
        }

        var subject = attribute.ConstructorArguments[1].Value;
        var name = subject switch
        {
            // The project's own module does not exist yet while this generator runs, so its name is read from the source.
            null or IErrorTypeSymbol => _WrittenType(syntax, subject as IErrorTypeSymbol, compilation),
            ITypeSymbol type => TypeNameText.Display(RoleTypeNames.Of(type)),
            var value => value as string,
        };

        return name is null
            ? null
            : new LocatedExemption(
                new HostExemption(
                    check,
                    new HostSubject(name, IsType: subject is not string),
                    !string.IsNullOrWhiteSpace(attribute.ConstructorArguments[2].Value as string)
                ),
                LocationInfo.From(syntax.GetLocation())
            );
    }

    private static string? _WrittenType(AttributeSyntax syntax, IErrorTypeSymbol? unbound, Compilation compilation)
    {
        var type = syntax
            .ArgumentList?.Arguments.Select(argument => argument.Expression)
            .OfType<TypeOfExpressionSyntax>()
            .FirstOrDefault()
            ?.Type;

        return type switch
        {
            null => null,
            // The name behind an alias is the one of the error, so using Own = Orders.AppModule counts too.
            IdentifierNameSyntax name
                when name.Identifier.ValueText is ModuleSource.ClassName || unbound?.Name is ModuleSource.ClassName =>
                $"{NamespaceName.From(compilation.AssemblyName ?? "")}.{ModuleSource.ClassName}",
            _ => TypeNameText.Display(type.ToString()),
        };
    }
}
