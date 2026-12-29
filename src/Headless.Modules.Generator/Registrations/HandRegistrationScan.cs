// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.Generator.Registrations;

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
            InvocationExpressionSyntax call => SyntaxNames.MethodOf(call) is { } method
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
            var method = SyntaxNames.MethodOf(call)!;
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
        SyntaxNames.LastPartOf(expression) is "ServiceDescriptor";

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
                _Add(SyntaxNames.Bind(model, type), service: null, HandRegistrationSource.Unknown);
            }
        }

        /// <summary>Reads a call that states a lifetime, such as <c>AddScoped</c> or <c>new ServiceDescriptor</c>.</summary>
        public void ReadLifetimeCall(
            InvocationExpressionSyntax? call,
            SeparatedSyntaxList<ArgumentSyntax> arguments,
            SeparatedSyntaxList<TypeSyntax> typeArguments
        )
        {
            var isStatic =
                call?.Expression is MemberAccessExpressionSyntax access
                && _Extensions.Contains(SyntaxNames.LastPartOf(access.Expression), StringComparer.Ordinal);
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
                var type = SyntaxNames.Bind(model, syntax);
                service ??= type;
                _Add(type, service, source);
            }

            var before = Found.Count;

            foreach (var expression in made)
            {
                _ReadMade(expression, service);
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
                    _Add(type, service, source);
                }
            }
        }

        private static bool _IsLifetime(ExpressionSyntax expression, string lifetime) =>
            expression is MemberAccessExpressionSyntax access
            && SyntaxNames.LastPartOf(access.Expression) is "ServiceLifetime"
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

        private void _ReadMade(ExpressionSyntax expression, ITypeSymbol? service)
        {
            foreach (var result in _ResultsOf(expression))
            {
                switch (result)
                {
                    case ObjectCreationExpressionSyntax creation:
                        _Add(SyntaxNames.Bind(model, creation.Type), service, HandRegistrationSource.Code);
                        break;
                    // Pricing pricing = new(clock); elsewhere the call names the type of new(...) itself.
                    case ImplicitObjectCreationExpressionSyntax
                    {
                        Parent: EqualsValueClauseSyntax { Parent.Parent: VariableDeclarationSyntax declaration }
                    }:
                        _Add(SyntaxNames.Bind(model, declaration.Type), service, HandRegistrationSource.Code);
                        break;
                    // ActivatorUtilities.CreateInstance<Pricing>(provider)
                    case InvocationExpressionSyntax call
                        when SyntaxNames.MethodOf(call)
                            is GenericNameSyntax { Identifier.ValueText: "CreateInstance" } create:
                        _Add(
                            SyntaxNames.Bind(model, create.TypeArgumentList.Arguments[0]),
                            service,
                            HandRegistrationSource.Code
                        );
                        break;
                    // provider.GetRequiredService<Pricing>() uses a registration and makes none.
                    case InvocationExpressionSyntax call
                        when SyntaxNames
                            .MethodOf(call)
                            ?.Identifier.ValueText.StartsWith("Get", StringComparison.Ordinal)
                            is true:
                        break;
                    // AddSingleton<IValidator<Order>>(rules), a factory that returns Create(), and target-typed
                    // new(...) assigned to a local. Few calls end here, and only the compiler knows the type.
                    case InvocationExpressionSyntax
                    or IdentifierNameSyntax
                    or MemberAccessExpressionSyntax
                    or ImplicitObjectCreationExpressionSyntax:
                        _Add(model.GetTypeInfo(result, cancellationToken).Type, service, HandRegistrationSource.Code);
                        break;
                }
            }
        }

        /// <summary>The expressions whose value a factory or an argument can give, read from the syntax alone.</summary>
        private static IEnumerable<ExpressionSyntax> _ResultsOf(
            ExpressionSyntax? expression,
            BlockSyntax? block = null,
            HashSet<string>? visitedLocals = null
        ) =>
            expression switch
            {
                null => [],
                AnonymousFunctionExpressionSyntax { ExpressionBody: { } body } => _ResultsOf(body),
                AnonymousFunctionExpressionSyntax { Block: { } lambdaBlock } => lambdaBlock
                    .DescendantNodes(_DescendInBlock)
                    .OfType<ReturnStatementSyntax>()
                    .SelectMany(statement => _ResultsOf(statement.Expression, lambdaBlock)),
                IdentifierNameSyntax local when block is not null => _ResultsOfLocal(block, local, visitedLocals),
                ParenthesizedExpressionSyntax parenthesized => _ResultsOf(
                    parenthesized.Expression,
                    block,
                    visitedLocals
                ),
                CastExpressionSyntax cast => _ResultsOf(cast.Expression, block, visitedLocals),
                PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } value =>
                    _ResultsOf(value.Operand, block, visitedLocals),
                ConditionalExpressionSyntax conditional => _ResultsOf(conditional.WhenTrue, block, visitedLocals)
                    .Concat(_ResultsOf(conditional.WhenFalse, block, visitedLocals)),
                BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } coalesce => _ResultsOf(
                        coalesce.Left,
                        block,
                        visitedLocals
                    )
                    .Concat(_ResultsOf(coalesce.Right, block, visitedLocals)),
                SwitchExpressionSyntax choice => choice.Arms.SelectMany(arm =>
                    _ResultsOf(arm.Expression, block, visitedLocals)
                ),
                _ => [expression],
            };

        private static bool _DescendInBlock(SyntaxNode node) =>
            node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax);

        private static List<ExpressionSyntax> _ResultsOfLocal(
            BlockSyntax block,
            IdentifierNameSyntax local,
            HashSet<string>? visitedLocals
        )
        {
            var name = local.Identifier.ValueText;
            var visited = visitedLocals ?? [with(StringComparer.Ordinal)];
            if (!visited.Add(name))
            {
                return [];
            }

            try
            {
                List<ExpressionSyntax> sources = [];

                if (_InitializerOf(block, name) is { } initializer)
                {
                    sources.Add(initializer);
                }

                foreach (var assignment in block.DescendantNodes(_DescendInBlock).OfType<AssignmentExpressionSyntax>())
                {
                    if (
                        assignment.RawKind == (int)SyntaxKind.SimpleAssignmentExpression
                        && assignment.Left is IdentifierNameSyntax target
                        && string.Equals(target.Identifier.ValueText, name, StringComparison.Ordinal)
                    )
                    {
                        sources.Add(assignment.Right);
                    }
                }

                // When the identifier is not initialized or assigned in the block (e.g. a field, parameter, or outer
                // local), keep the identifier itself so _ReadMade binds its type.
                return sources.Count > 0
                    ? [.. sources.SelectMany(source => _ResultsOf(source, block, visited))]
                    : [local];
            }
            finally
            {
                visited.Remove(name);
            }
        }

        private static ExpressionSyntax? _InitializerOf(BlockSyntax block, string local) =>
            block
                .DescendantNodes(_DescendInBlock)
                .OfType<VariableDeclaratorSyntax>()
                .FirstOrDefault(variable =>
                    string.Equals(variable.Identifier.ValueText, local, StringComparison.Ordinal)
                )
                ?.Initializer?.Value;

        private void _Add(ITypeSymbol? type, ITypeSymbol? service, HandRegistrationSource source)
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

                Found.Add(new HandRegistration(ClassNames.MetadataNameOf(named), behind, source));
            }
        }
    }
}
