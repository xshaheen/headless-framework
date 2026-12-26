// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Registrations;

/// <summary>
/// Finds the classes of the project that somebody registers by hand, so that the module does not take over a class whose
/// lifetime is already decided, and no rule reports one as missing.
/// </summary>
/// <remarks>
/// It reads names, not calls: a method whose name starts like a registration and that names a class counts, whatever its
/// receiver is. A registration that names no class, such as an assembly scan, stays unseen here, and
/// <c>ModuleServices.AddMissing</c> sees it when the application starts.
/// </remarks>
internal static class HandRegistrationScan
{
    private static readonly string[] _Prefixes = ["Add", "TryAdd", "Replace", "Register", "Decorate"];

    // Called as a method, each takes the collection as its first argument.
    private static readonly string[] _Extensions =
    [
        "ServiceCollectionServiceExtensions",
        "ServiceCollectionDescriptorExtensions",
    ];
    private static readonly string[] _Lifetimes = ["Singleton", "Scoped", "Transient"];

    // A keyed service never answers a constructor that asks for the class. The others name a class only to find its
    // assembly.
    private static readonly string[] _Excluded = ["Keyed", "Assembl", "Containing"];

    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node switch
        {
            InvocationExpressionSyntax call => _MethodOf(call) is { } method
                && (
                    _IsLifetimeMethod(call, method.Identifier.ValueText)
                        // Without an argument or a type argument there is nothing to read.
                        ? method is GenericNameSyntax || call.ArgumentList.Arguments.Count > 0
                        : _IsRegistration(method.Identifier.ValueText)
                            // list.Add(typeof(Order)) puts a type in a list.
                            && (
                                method is GenericNameSyntax
                                || (
                                    method.Identifier.ValueText is not "Add"
                                    && call.ArgumentList.Arguments.Any(_IsTypeOf)
                                )
                            )
                ),
            ObjectCreationExpressionSyntax creation => _IsServiceDescriptor(creation.Type)
                && creation.ArgumentList is not null,
            _ => false,
        };

    public static EquatableArray<HandRegistration> Parse(
        GeneratorSyntaxContext context,
        CancellationToken cancellationToken
    )
    {
        var reader = new Reader(context.SemanticModel, cancellationToken);

        if (context.Node is ObjectCreationExpressionSyntax creation)
        {
            reader.ReadLifetimeCall(call: null, creation.ArgumentList!.Arguments, []);
        }
        else
        {
            var call = (InvocationExpressionSyntax)context.Node;
            var method = _MethodOf(call)!;
            var typeArguments = method is GenericNameSyntax generic ? generic.TypeArgumentList.Arguments : [];

            if (_IsLifetimeMethod(call, method.Identifier.ValueText))
            {
                reader.ReadLifetimeCall(call, call.ArgumentList.Arguments, typeArguments);
            }
            else
            {
                reader.ReadNames(call.ArgumentList.Arguments, typeArguments);
            }
        }

        return reader.Found.ToEquatableArray();
    }

    private static SimpleNameSyntax? _MethodOf(InvocationExpressionSyntax call) =>
        call.Expression switch
        {
            MemberAccessExpressionSyntax access => access.Name,
            SimpleNameSyntax name => name,
            MemberBindingExpressionSyntax binding => binding.Name,
            _ => null,
        };

    private static bool _IsRegistration(string method) =>
        _Prefixes.Any(prefix => method.StartsWith(prefix, StringComparison.Ordinal))
        && !_Excluded.Any(part => method.Contains(part));

    private static bool _IsLifetimeMethod(InvocationExpressionSyntax call, string method)
    {
        if (call.Expression is MemberAccessExpressionSyntax access && _IsServiceDescriptor(access.Expression))
        {
            return method is "Describe" || _Lifetimes.Contains(method, StringComparer.Ordinal);
        }

        var lifetime =
            method.StartsWith("TryAdd", StringComparison.Ordinal) ? method.Substring(6)
            : method.StartsWith("Add", StringComparison.Ordinal) ? method.Substring(3)
            : "";

        return _Lifetimes.Contains(lifetime, StringComparer.Ordinal);
    }

    private static bool _IsServiceDescriptor(ExpressionSyntax expression) =>
        _LastNameOf(expression) is "ServiceDescriptor";

    private static string? _LastNameOf(ExpressionSyntax expression) =>
        (
            expression switch
            {
                MemberAccessExpressionSyntax access => access.Name,
                QualifiedNameSyntax qualified => qualified.Right,
                AliasQualifiedNameSyntax alias => alias.Name,
                _ => expression as SimpleNameSyntax,
            }
        )
            ?.Identifier
            .ValueText;

    private static bool _IsTypeOf(ArgumentSyntax argument) => argument.Expression is TypeOfExpressionSyntax;

    private sealed class Reader(SemanticModel model, CancellationToken cancellationToken)
    {
        public List<HandRegistration> Found { get; } = [];

        public void ReadNames(
            SeparatedSyntaxList<ArgumentSyntax> arguments,
            SeparatedSyntaxList<TypeSyntax> typeArguments
        )
        {
            foreach (var type in _NamedTypes(arguments, typeArguments))
            {
                _Add(_Bind(type), service: null, HandRegistrationSource.Unknown, isSingleton: false);
            }
        }

        /// <summary>Reads a call that states a lifetime, such as <c>AddScoped</c> or <c>new ServiceDescriptor</c>.</summary>
        public void ReadLifetimeCall(
            InvocationExpressionSyntax? call,
            SeparatedSyntaxList<ArgumentSyntax> arguments,
            SeparatedSyntaxList<TypeSyntax> typeArguments
        )
        {
            var isSingleton =
                (
                    call is not null
                    && _MethodOf(call)!.Identifier.ValueText.EndsWith("Singleton", StringComparison.Ordinal)
                ) || arguments.Any(argument => _IsLifetime(argument.Expression, "Singleton"));
            var isStatic =
                call?.Expression is MemberAccessExpressionSyntax access
                && _Extensions.Contains(_LastNameOf(access.Expression), StringComparer.Ordinal);
            // What is neither a type nor a lifetime is an object or a factory.
            var made = arguments
                .Skip(isStatic ? 1 : 0)
                .Select(argument => argument.Expression)
                .Where(expression =>
                    expression is not TypeOfExpressionSyntax
                    && !_Lifetimes.Any(lifetime => _IsLifetime(expression, lifetime))
                )
                .ToList();
            var source = made.Count == 0 ? HandRegistrationSource.Container : HandRegistrationSource.Code;
            // The first type is the service, and any other is the class behind it.
            ITypeSymbol? service = null;

            foreach (var syntax in _NamedTypes(arguments, typeArguments))
            {
                var type = _Bind(syntax);
                service ??= type;
                _Add(type, service, source, isSingleton);
            }

            var before = Found.Count;

            foreach (var expression in made)
            {
                _ReadMade(expression, service, isSingleton);
            }

            // Only the compiler knows the type of AddSingleton(settings) or AddScoped(Create).
            if (service is null && Found.Count == before && call is not null)
            {
                foreach (
                    var type in (model.GetSymbolInfo(call, cancellationToken).Symbol as IMethodSymbol)?.TypeArguments
                        ?? []
                )
                {
                    service ??= type;
                    _Add(type, service, source, isSingleton);
                }
            }
        }

        private static bool _IsLifetime(ExpressionSyntax expression, string lifetime) =>
            expression
                is MemberAccessExpressionSyntax
                {
                    Expression: SimpleNameSyntax { Identifier.ValueText: "ServiceLifetime" }
                } access
            && string.Equals(access.Name.Identifier.ValueText, lifetime, StringComparison.Ordinal);

        private static IEnumerable<TypeSyntax> _NamedTypes(
            SeparatedSyntaxList<ArgumentSyntax> arguments,
            SeparatedSyntaxList<TypeSyntax> typeArguments
        ) =>
            typeArguments.Concat(
                arguments
                    .Select(argument => argument.Expression)
                    .OfType<TypeOfExpressionSyntax>()
                    .Select(type => type.Type)
            );

        private void _ReadMade(ExpressionSyntax expression, ITypeSymbol? service, bool isSingleton)
        {
            foreach (var result in _ResultsOf(expression))
            {
                switch (result)
                {
                    case ObjectCreationExpressionSyntax creation:
                        _Add(_Bind(creation.Type), service, HandRegistrationSource.Code, isSingleton);
                        break;
                    // Pricing pricing = new(clock); elsewhere the call names the type of new(...) itself.
                    case ImplicitObjectCreationExpressionSyntax
                    {
                        Parent: EqualsValueClauseSyntax { Parent.Parent: VariableDeclarationSyntax declaration }
                    }:
                        _Add(_Bind(declaration.Type), service, HandRegistrationSource.Code, isSingleton);
                        break;
                    // ActivatorUtilities.CreateInstance<Pricing>(provider)
                    case InvocationExpressionSyntax call
                        when _MethodOf(call) is GenericNameSyntax { Identifier.ValueText: "CreateInstance" } create:
                        _Add(
                            _Bind(create.TypeArgumentList.Arguments[0]),
                            service,
                            HandRegistrationSource.Code,
                            isSingleton
                        );
                        break;
                    // provider.GetRequiredService<Pricing>() uses a registration and makes none.
                    case InvocationExpressionSyntax call
                        when _MethodOf(call)?.Identifier.ValueText.StartsWith("Get", StringComparison.Ordinal) is true:
                        break;
                    // AddSingleton<IValidator<Order>>(rules) and a factory that returns Create(). Few calls end here, and
                    // only the compiler knows the type.
                    case InvocationExpressionSyntax or IdentifierNameSyntax or MemberAccessExpressionSyntax:
                        _Add(
                            model.GetTypeInfo(result, cancellationToken).Type,
                            service,
                            HandRegistrationSource.Code,
                            isSingleton
                        );
                        break;
                }
            }
        }

        /// <summary>The expressions whose value a factory or an argument can give, read from the syntax alone.</summary>
        private static IEnumerable<ExpressionSyntax> _ResultsOf(ExpressionSyntax? expression) =>
            expression switch
            {
                null => [],
                AnonymousFunctionExpressionSyntax { ExpressionBody: { } body } => _ResultsOf(body),
                AnonymousFunctionExpressionSyntax { Block: { } block } => block
                    .DescendantNodes(static node =>
                        node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax)
                    )
                    .OfType<ReturnStatementSyntax>()
                    .SelectMany(statement =>
                        statement.Expression is IdentifierNameSyntax local
                            ? _ResultsOf(_InitializerOf(block, local.Identifier.ValueText))
                            : _ResultsOf(statement.Expression)
                    ),
                ParenthesizedExpressionSyntax parenthesized => _ResultsOf(parenthesized.Expression),
                CastExpressionSyntax cast => _ResultsOf(cast.Expression),
                PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } value =>
                    _ResultsOf(value.Operand),
                ConditionalExpressionSyntax conditional => _ResultsOf(conditional.WhenTrue)
                    .Concat(_ResultsOf(conditional.WhenFalse)),
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce => _ResultsOf(
                        coalesce.Left
                    )
                    .Concat(_ResultsOf(coalesce.Right)),
                SwitchExpressionSyntax choice => choice.Arms.SelectMany(arm => _ResultsOf(arm.Expression)),
                _ => [expression],
            };

        private static ExpressionSyntax? _InitializerOf(BlockSyntax block, string local) =>
            block
                .DescendantNodes()
                .OfType<VariableDeclaratorSyntax>()
                .FirstOrDefault(variable =>
                    string.Equals(variable.Identifier.ValueText, local, StringComparison.Ordinal)
                )
                ?.Initializer?.Value;

        // Binds the name alone, as the type around the call sees it. GetTypeInfo, or a position inside a factory, would bind
        // the method or the lambda first, for every call.
        private ITypeSymbol? _Bind(TypeSyntax type)
        {
            var body = type.FirstAncestorOrSelf<TypeDeclarationSyntax>()?.OpenBraceToken ?? default;
            var position = body.Span.IsEmpty || body.SpanStart > type.SpanStart ? type.SpanStart : body.Span.End;

            return model.GetSpeculativeTypeInfo(position, type, SpeculativeBindingOption.BindAsTypeOrNamespace).Type;
        }

        private void _Add(ITypeSymbol? type, ITypeSymbol? service, HandRegistrationSource source, bool isSingleton)
        {
            if (
                type is INamedTypeSymbol { TypeKind: TypeKind.Class } named
                && SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, model.Compilation.Assembly)
            )
            {
                var behind =
                    service is INamedTypeSymbol other && !SymbolEqualityComparer.Default.Equals(other, named)
                        ? ClassNames.MetadataNameOf(other)
                        : null;

                Found.Add(new HandRegistration(ClassNames.MetadataNameOf(named), behind, source, isSingleton));
            }
        }
    }
}
