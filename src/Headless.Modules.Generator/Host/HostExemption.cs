// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator.Host;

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
            .Attributes.Select(attribute => _Parse(attribute, cancellationToken))
            .OfType<LocatedExemption>()
            .ToEquatableArray();

    private static LocatedExemption? _Parse(AttributeData attribute, CancellationToken cancellationToken)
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
            // A type that another generator writes does not exist yet, so its name is read from the source.
            null or IErrorTypeSymbol => _WrittenType(syntax),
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

    private static string? _WrittenType(AttributeSyntax syntax)
    {
        var type = syntax
            .ArgumentList?.Arguments.Select(argument => argument.Expression)
            .OfType<TypeOfExpressionSyntax>()
            .FirstOrDefault()
            ?.Type;

        return type is null ? null : TypeNameText.Display(type.ToString());
    }
}
