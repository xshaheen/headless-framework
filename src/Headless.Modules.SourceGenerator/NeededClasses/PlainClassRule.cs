// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.NeededClasses;

/// <summary>
/// The closed rule that says whether a class is safe to register as scoped: it does the same thing whether one object or
/// a hundred exist, because all it holds is what the container gave it.
/// </summary>
/// <remarks>
/// The rule judges a class by its own shape. A class it takes is judged by itself, so one that does not qualify says
/// nothing about the classes above it. Everything the rule does not know is refused, because a wrong lifetime fails in
/// silence and a refusal is a message.
/// </remarks>
internal sealed class PlainClassRule(Compilation compilation, CancellationToken cancellationToken)
{
    private static readonly (string Namespace, string Name)[] _LifetimeContracts =
    [
        ("System", "IDisposable"),
        ("System", "IAsyncDisposable"),
        ("Microsoft.Extensions.Hosting", "IHostedService"),
        ("Headless.Hosting", "IInitializer"),
    ];

    public PlainClassRefusal? WhyNot(INamedTypeSymbol type)
    {
        var name = PlainClassRefusal.NameOf(type);

        if (type.IsAbstract)
        {
            return new("it is abstract", $"'services.AddScoped<{name}, TheClassToUse>()'");
        }

        if (type.IsGenericType)
        {
            return new("it is generic", $"'services.AddScoped(typeof({_OpenNameOf(type)}))'");
        }

        if (type.IsRecord)
        {
            return new("it is a record, which holds data", _Factory(name));
        }

        if (!GeneratedCodeAccessibility.IsAccessible(type))
        {
            return new("generated code cannot name a private, protected, or file-local class", _Scoped(name));
        }

        if (_LifetimeContractOf(type) is { } contract)
        {
            return new($"it implements {contract}, so its lifetime decides more than who shares it", _Either(name));
        }

        var constructors = new ClassConstructors(type, compilation, cancellationToken).Public.ToList();

        if (constructors.Count != 1)
        {
            return new(
                constructors.Count == 0 ? "it has no public constructor" : "it has several public constructors",
                _Factory(name)
            );
        }

        foreach (var parameter in constructors[0].Parameters)
        {
            if (_WhyNot(parameter, name) is { } refusal)
            {
                return refusal;
            }
        }

        return _StateOf(type, constructors[0].Symbol) is { } state ? new(state, _Either(name)) : null;
    }

    private static string _OpenNameOf(INamedTypeSymbol type) =>
        (type.ContainingType is { } container ? _OpenNameOf(container) + "." : "")
        + type.Name
        + (type.Arity == 0 ? "" : "<" + new string(',', type.Arity - 1) + ">");

    private static string _Scoped(string name) => $"'services.AddScoped<{name}>()'";

    private static string _Either(string name) =>
        $"'services.AddSingleton<{name}>()' for one object or 'services.AddScoped<{name}>()' for one in each request";

    private static string _Factory(string name) => $"'services.AddScoped(provider => new {name}(...))'";

    private static string? _LifetimeContractOf(INamedTypeSymbol type) =>
        type
            .AllInterfaces.Select(contract =>
                _LifetimeContracts.Any(known =>
                    string.Equals(known.Name, contract.Name, StringComparison.Ordinal)
                    && string.Equals(
                        known.Namespace,
                        contract.ContainingNamespace.ToDisplayString(),
                        StringComparison.Ordinal
                    )
                )
                    ? contract.Name
                    : null
            )
            .FirstOrDefault(contract => contract is not null);

    private static PlainClassRefusal? _WhyNot(ConstructorParameter parameter, string name)
    {
        var type = parameter.Type;

        if (UnresolvedDependency.HasErrorType(type))
        {
            return new($"{Takes()}, which the build cannot find at this point", _Scoped(name));
        }

        if (ClassConstructors.IsValue(type))
        {
            return new($"{Takes()}, which is a value and not a service", _Factory(name));
        }

        if (type is not INamedTypeSymbol named || type.TypeKind is not (TypeKind.Class or TypeKind.Interface))
        {
            return new($"{Takes()}, which the container does not hold by itself", _Scoped(name));
        }

        if (type.TypeKind is TypeKind.Interface)
        {
            return _IsPlainCollection(named)
                ? new($"{Takes()}, which the container does not hold by itself", _Scoped(name))
                : null;
        }

        if (parameter.IsKeyed)
        {
            return new($"{Takes()} under a key", _Scoped(name));
        }

        var origin = named.ContainingNamespace.ToDisplayString() + "." + named.MetadataName;

        return origin switch
        {
            // Only AddHttpClient gives it a client with a handler that is replaced in time.
            "System.Net.Http.HttpClient" => new(Takes(), $"'services.AddHttpClient<{name}>()'"),
            "System.Lazy`1" => new($"{Takes()}, which the container does not hold by itself", _Scoped(name)),
            _ when named.IsRecord => new($"{Takes()}, which is a record and holds data", _Factory(name)),
            _ => null,
        };

        // Most parameters are fine, and only a message needs the name.
        string Takes() => $"its constructor takes '{type.ToDisplayString()}'";
    }

    // The container builds IEnumerable<T> from the services of T, and T is a service when it is an interface.
    private static bool _IsPlainCollection(INamedTypeSymbol type) =>
        type.OriginalDefinition.SpecialType is SpecialType.System_Collections_Generic_IEnumerable_T
            ? type.TypeArguments[0].TypeKind != TypeKind.Interface
            : type.ContainingNamespace.ToDisplayString().StartsWith("System.Collections", StringComparison.Ordinal);

    /// <summary>Says what an object of <paramref name="type"/> keeps beside its constructor parameters.</summary>
    private string? _StateOf(INamedTypeSymbol type, IMethodSymbol? constructor)
    {
        for (var (current, called) = (type, constructor); ; )
        {
            var level = new Level(current, compilation, cancellationToken);

            if (level.Read(called) is { } state)
            {
                return state;
            }

            if (current.BaseType is not { SpecialType: not SpecialType.System_Object } parent)
            {
                return null;
            }

            // The metadata of a reference leaves out private fields, so no fields there means nothing. An editor hands over
            // the source of a referenced project instead, and must decide the same.
            if (!SymbolEqualityComparer.Default.Equals(parent.ContainingAssembly, compilation.Assembly))
            {
                return $"its base class '{parent.ToDisplayString()}' is in another project, and the build cannot see what it keeps";
            }

            if (level.BaseConstructor is not { } next)
            {
                return "the build cannot tell which constructor of its base class runs";
            }

            (current, called) = (parent, next);
        }
    }

    /// <summary>One class of the inheritance chain, read from its source.</summary>
    private sealed class Level(INamedTypeSymbol type, Compilation compilation, CancellationToken cancellationToken)
    {
        private const string _DoesMore = "its constructor does more than keep its parameters";

        private readonly HashSet<string> _stored = [with(StringComparer.Ordinal)];
        private readonly List<TypeDeclarationSyntax> _parts =
        [
            .. type
                .DeclaringSyntaxReferences.Select(reference => reference.GetSyntax(cancellationToken))
                .OfType<TypeDeclarationSyntax>(),
        ];

        /// <summary>The base class's constructor that the one read last calls.</summary>
        public IMethodSymbol? BaseConstructor { get; private set; }

        /// <param name="constructor">The constructor the container calls, or null for one without a declaration of its own.</param>
        public string? Read(IMethodSymbol? constructor)
        {
            if (_ReadConstructors(constructor) is { } reason)
            {
                return reason;
            }

            var primary = _parts.Find(part => part.ParameterList is not null)?.ParameterList;
            var parameters = _NamesOf(primary);

            return _StateOfMembers(parameters) ?? _WrittenParameterOf(parameters) ?? _LockOf();
        }

        // Follows this(...) from the constructor the container calls to the one that calls the base class.
        private string? _ReadConstructors(IMethodSymbol? constructor)
        {
            // Two constructors that call each other are an error, and the generator still runs on the code that has it.
            HashSet<IMethodSymbol> followed = [with(SymbolEqualityComparer.Default)];

            for (var current = constructor; ; )
            {
                var syntax = current?.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);

                if (syntax is ConstructorDeclarationSyntax declaration)
                {
                    var parameters = _NamesOf(declaration.ParameterList);

                    if (_ReadBody(declaration, parameters) is { } reason)
                    {
                        return reason;
                    }

                    if (declaration.Initializer is not { } initializer)
                    {
                        break;
                    }

                    if (!_PassesParameters(initializer.ArgumentList, parameters))
                    {
                        return "its constructor passes another one something other than its parameters";
                    }

                    var target = _SymbolOf(initializer);

                    if (initializer.IsKind(SyntaxKind.BaseConstructorInitializer))
                    {
                        BaseConstructor = target;

                        return null;
                    }

                    if (target is null || !followed.Add(target))
                    {
                        return "the build cannot tell which of its constructors runs";
                    }

                    current = target;

                    continue;
                }

                if (
                    _parts
                        .Select(part =>
                            part.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault()
                        )
                        .FirstOrDefault(call => call is not null) is
                    { } baseCall
                )
                {
                    var parameters = _NamesOf(_parts.First(part => part.ParameterList is not null).ParameterList);

                    if (!_PassesParameters(baseCall.ArgumentList, parameters))
                    {
                        return "it passes its base class something other than its constructor parameters";
                    }

                    BaseConstructor = _SymbolOf(baseCall);

                    return null;
                }

                break;
            }

            BaseConstructor = type.BaseType?.InstanceConstructors.FirstOrDefault(candidate =>
                candidate.Parameters.IsEmpty
            );

            return null;
        }

        private IMethodSymbol? _SymbolOf(SyntaxNode call) =>
            compilation.GetSemanticModel(call.SyntaxTree).GetSymbolInfo(call, cancellationToken).Symbol
            as IMethodSymbol;

        private string? _ReadBody(ConstructorDeclarationSyntax constructor, HashSet<string> parameters)
        {
            if (constructor.ExpressionBody is { } body)
            {
                return _ReadExpression(body.Expression, parameters);
            }

            foreach (var statement in constructor.Body?.Statements ?? [])
            {
                var reason = statement switch
                {
                    ExpressionStatementSyntax expression => _ReadExpression(expression.Expression, parameters),
                    // if (clock is null) throw ...
                    IfStatementSyntax { Else: null } check
                        when _IsNullCheck(check.Condition, parameters) && _Throws(check.Statement) => null,
                    EmptyStatementSyntax => null,
                    _ => _DoesMore,
                };

                if (reason is not null)
                {
                    return reason;
                }
            }

            return null;
        }

        private static bool _Throws(StatementSyntax statement) =>
            statement is ThrowStatementSyntax
            || (statement is BlockSyntax { Statements.Count: 1 } block && block.Statements[0] is ThrowStatementSyntax);

        private string? _ReadExpression(ExpressionSyntax expression, HashSet<string> parameters)
        {
            if (_IsGuard(expression, parameters))
            {
                return null;
            }

            if (
                expression is not AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } set
            )
            {
                return _DoesMore;
            }

            // (_clock, _store) = (clock, store)
            if (
                set is { Left: TupleExpressionSyntax left, Right: TupleExpressionSyntax right }
                && left.Arguments.Count == right.Arguments.Count
            )
            {
                return left
                    .Arguments.Zip(right.Arguments, (target, value) =>
                        _ReadAssignment(target.Expression, value.Expression, parameters)
                    )
                    .FirstOrDefault(reason => reason is not null);
            }

            return _ReadAssignment(set.Left, set.Right, parameters);
        }

        private string? _ReadAssignment(ExpressionSyntax target, ExpressionSyntax value, HashSet<string> parameters)
        {
            var name = target switch
            {
                IdentifierNameSyntax identifier => identifier.Identifier.ValueText,
                MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access => access
                    .Name
                    .Identifier
                    .ValueText,
                _ => null,
            };

            if (name is null)
            {
                return _DoesMore;
            }

            if (!_IsParameter(value, parameters))
            {
                return $"'{name}' holds something other than a constructor parameter";
            }

            _stored.Add(name);

            // A static field, or a member of the base class, belongs to more than this object.
            return
                string.Equals(name, "_", StringComparison.Ordinal)
                || type.GetMembers(name)
                    .Any(member =>
                        member is IFieldSymbol { IsStatic: false }
                        || (member is IPropertySymbol { IsStatic: false } property && _OnlyKeeps(property))
                    )
                ? null
                : _DoesMore;
        }

        // Setting any other property runs code, here or in a class that overrides it.
        private bool _OnlyKeeps(IPropertySymbol property) =>
            property is { IsVirtual: false, IsOverride: false, IsAbstract: false }
            && _SyntaxOf(property) is PropertyDeclarationSyntax syntax
            && _HasPlainAccessors(syntax);

        private static bool _HasPlainAccessors(PropertyDeclarationSyntax syntax) =>
            syntax.AccessorList?.Accessors.All(accessor => accessor is { Body: null, ExpressionBody: null }) is true;

        // To show the members of a class with a primary constructor, the compiler binds its whole body first. Most classes
        // keep nothing but those parameters, and their source says so.
        private string? _StateOfMembers(HashSet<string> parameters) =>
            _parts.TrueForAll(part => part.Members.All(_KeepsNothing))
                ? null
                : type.GetMembers()
                    .Select(member => _StateOf(member, parameters))
                    .FirstOrDefault(state => state is not null);

        private static bool _KeepsNothing(MemberDeclarationSyntax member) =>
            member switch
            {
                BaseFieldDeclarationSyntax field => _BelongsToTheClass(field.Modifiers),
                PropertyDeclarationSyntax property => _BelongsToTheClass(property.Modifiers)
                    // An expression can keep its value in the field keyword.
                    || (
                        property.ExpressionBody is { } body
                        && !body.DescendantTokens().Any(token => token.ValueText is "field")
                    ),
                _ => true,
            };

        private static bool _BelongsToTheClass(SyntaxTokenList modifiers) =>
            modifiers.Any(SyntaxKind.StaticKeyword) || modifiers.Any(SyntaxKind.ConstKeyword);

        private string? _StateOf(ISymbol member, HashSet<string> parameters)
        {
            if (member.IsStatic)
            {
                return null;
            }

            switch (member)
            {
                case IEventSymbol @event when _SyntaxOf(@event) is VariableDeclaratorSyntax:
                    return $"its event '{@event.Name}' keeps who listens";
                // The compiler keeps a primary constructor's parameter in a field that is not read-only, and shows it only
                // once something bound the class. _WrittenParameterOf reads the parameter instead.
                case IFieldSymbol { IsImplicitlyDeclared: true, AssociatedSymbol: null }:
                    return null;
                case IFieldSymbol { IsConst: false, AssociatedSymbol: null } field:
                    if (!field.IsReadOnly)
                    {
                        return $"its field '{field.Name}' can change";
                    }

                    return _WhyNotStored(
                        field,
                        (_SyntaxOf(field) as VariableDeclaratorSyntax)?.Initializer,
                        parameters
                    );
                case IFieldSymbol { AssociatedSymbol: IPropertySymbol property }:
                    return _StateOf(property, parameters);
                default:
                    return null;
            }
        }

        // The property has a hidden field, because the compiler shows one here.
        private string? _StateOf(IPropertySymbol property, HashSet<string> parameters)
        {
            if (_SyntaxOf(property) is not PropertyDeclarationSyntax syntax)
            {
                return $"its property '{property.Name}' can change";
            }

            // An accessor with a body uses the field keyword, so it can change what it keeps.
            return _HasPlainAccessors(syntax) && property.SetMethod is null or { IsInitOnly: true }
                ? _WhyNotStored(property, syntax.Initializer, parameters)
                : $"its property '{property.Name}' can change";
        }

        private string? _WhyNotStored(
            ISymbol member,
            EqualsValueClauseSyntax? initializer,
            HashSet<string> parameters
        ) =>
            (initializer is null ? _stored.Contains(member.Name) : _IsParameter(initializer.Value, parameters))
                ? null
                : $"'{member.Name}' holds something other than a constructor parameter";

        private string? _WrittenParameterOf(HashSet<string> parameters)
        {
            if (parameters.Count == 0)
            {
                return null;
            }

            var written = _parts
                .SelectMany(part => part.DescendantNodes())
                .OfType<IdentifierNameSyntax>()
                .FirstOrDefault(name =>
                    parameters.Contains(name.Identifier.ValueText)
                    && _IsWritten(name)
                    && compilation.GetSemanticModel(name.SyntaxTree).GetSymbolInfo(name, cancellationToken).Symbol
                        is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } }
                );

            return written is null ? null : $"it changes its constructor parameter '{written.Identifier.ValueText}'";
        }

        // It keeps two callers of one object apart. With an object for each request it no longer does.
        private string? _LockOf() =>
            _parts
                .SelectMany(part => part.DescendantNodes())
                .Any(node =>
                    node is LockStatementSyntax { Expression: ThisExpressionSyntax }
                    || (
                        node is AttributeSyntax { ArgumentList: { } arguments }
                        && arguments
                            .DescendantNodes()
                            .OfType<IdentifierNameSyntax>()
                            .Any(name => name.Identifier.ValueText is "Synchronized")
                    )
                )
                ? "it locks itself, so its callers must share one object"
                : null;

        private static bool _IsWritten(ExpressionSyntax expression) =>
            expression.Parent switch
            {
                AssignmentExpressionSyntax set => set.Left == expression,
                PrefixUnaryExpressionSyntax prefix => prefix.IsKind(SyntaxKind.PreIncrementExpression)
                    || prefix.IsKind(SyntaxKind.PreDecrementExpression),
                PostfixUnaryExpressionSyntax postfix => postfix.IsKind(SyntaxKind.PostIncrementExpression)
                    || postfix.IsKind(SyntaxKind.PostDecrementExpression),
                RefExpressionSyntax => true,
                ParenthesizedExpressionSyntax parenthesized => _IsWritten(parenthesized),
                ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword } =>
                    true,
                // (clock, store) = Read()
                ArgumentSyntax { Parent: TupleExpressionSyntax tuple } => _IsWritten(tuple),
                _ => false,
            };

        private static bool _PassesParameters(ArgumentListSyntax arguments, HashSet<string> parameters) =>
            arguments.Arguments.All(argument => _IsParameter(argument.Expression, parameters));

        /// <summary>Whether <paramref name="expression"/> is a constructor parameter as it came, checked or not.</summary>
        private static bool _IsParameter(ExpressionSyntax expression, HashSet<string> parameters) =>
            expression switch
            {
                IdentifierNameSyntax name => parameters.Contains(name.Identifier.ValueText),
                ParenthesizedExpressionSyntax parenthesized => _IsParameter(parenthesized.Expression, parameters),
                PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression } value =>
                    _IsParameter(value.Operand, parameters),
                BinaryExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.CoalesceExpression,
                    Right: ThrowExpressionSyntax
                } check => _IsParameter(check.Left, parameters),
                // Argument.IsNotNull(clock) returns the clock.
                InvocationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } call => _IsGuard(call, parameters)
                    && _IsParameter(call.ArgumentList.Arguments[0].Expression, parameters),
                _ => false,
            };

        // A guard throws or does nothing, and the names of the common ones are enough to know it. What it is given must do
        // nothing either.
        private static bool _IsGuard(ExpressionSyntax expression, HashSet<string> parameters) =>
            expression is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax access } call
            && call.ArgumentList.Arguments.All(argument =>
                argument.Expression is LiteralExpressionSyntax
                || argument.Expression
                    is InvocationExpressionSyntax
                    {
                        Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" }
                    }
                || _IsParameter(argument.Expression, parameters)
                || _IsNullCheck(argument.Expression, parameters)
            )
            && _ReceiversOf(access.Expression)
                .Any(receiver =>
                    receiver is "Argument" or "Guard" or "Ensure"
                    || (
                        receiver.EndsWith("Exception", StringComparison.Ordinal)
                        && access.Name.Identifier.ValueText.StartsWith("ThrowIf", StringComparison.Ordinal)
                    )
                );

        private static bool _IsNullCheck(ExpressionSyntax expression, HashSet<string> parameters) =>
            expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => _IsNullCheck(parenthesized.Expression, parameters),
                IsPatternExpressionSyntax check => _IsParameter(check.Expression, parameters)
                    && check.Pattern
                        is ConstantPatternSyntax { Expression.RawKind: (int)SyntaxKind.NullLiteralExpression }
                            or UnaryPatternSyntax
                            {
                                Pattern: ConstantPatternSyntax
                                {
                                    Expression.RawKind: (int)SyntaxKind.NullLiteralExpression
                                }
                            },
                BinaryExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.LogicalOrExpression or (int)SyntaxKind.LogicalAndExpression
                } both => _IsNullCheck(both.Left, parameters) && _IsNullCheck(both.Right, parameters),
                BinaryExpressionSyntax
                {
                    RawKind: (int)SyntaxKind.EqualsExpression or (int)SyntaxKind.NotEqualsExpression
                } equality => (
                    equality.Right.IsKind(SyntaxKind.NullLiteralExpression) && _IsParameter(equality.Left, parameters)
                )
                    || (
                        equality.Left.IsKind(SyntaxKind.NullLiteralExpression)
                        && _IsParameter(equality.Right, parameters)
                    ),
                _ => false,
            };

        private static IEnumerable<string> _ReceiversOf(ExpressionSyntax receiver) =>
            receiver switch
            {
                MemberAccessExpressionSyntax access => _ReceiversOf(access.Expression)
                    .Append(access.Name.Identifier.ValueText),
                SimpleNameSyntax name => [name.Identifier.ValueText],
                _ => [],
            };

        private static HashSet<string> _NamesOf(ParameterListSyntax? parameters) =>
            new(
                parameters?.Parameters.Select(parameter => parameter.Identifier.ValueText) ?? [],
                StringComparer.Ordinal
            );

        private SyntaxNode? _SyntaxOf(ISymbol member) =>
            member.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
    }
}
