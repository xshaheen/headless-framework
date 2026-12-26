// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Host;

/// <summary>
/// Finds what the project adds, sends, handles, subscribes to, and names by hand. The host's build needs it from every
/// project, because an infrastructure project may add the modules, and a library may send a request that nobody handles.
/// </summary>
/// <remarks>
/// It reads the place, not whether the place runs: a module added inside an <see langword="if"/> counts.
/// </remarks>
internal static class ProjectUseScan
{
    private const string _Mediator = "Headless.Mediator";

    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node switch
        {
            TypeSyntax type when _IsAddedModule(type) => true,
            GenericNameSyntax name => _KindOf(name) is not null,
            InvocationExpressionSyntax { ArgumentList.Arguments.Count: > 0 } call => _IsSend(call)
                || _TopicUseOf(call) is not null,
            _ => false,
        };

    public static ProjectUse? Parse(GeneratorSyntaxContext context, CancellationToken cancellationToken)
    {
        var model = context.SemanticModel;

        if (context.Node is InvocationExpressionSyntax call)
        {
            return _TopicUseOf(call) is { } topicUse
                ? _ParseTopicUse(model, call, topicUse, cancellationToken)
                : _ParseSend(model, call, cancellationToken);
        }

        var name = (TypeSyntax)context.Node;

        if (_IsAddedModule(name))
        {
            return _ParseModule(model, name);
        }

        var method = (GenericNameSyntax)name;
        var request = SyntaxNames.Bind(model, method.TypeArgumentList.Arguments[0]);

        return _KindOf(method) is HostFactKinds.RequestSent
            ? _Sent(request, model.Compilation)
            : _Use(HostFactKinds.RequestHandled, request, model.Compilation);
    }

    // A send finds only what AddRequestHandler registered. It never asks the container for an IRequestHandler<Order>, so
    // AddScoped<IRequestHandler<Order>, Handler>() handles nothing.
    private static string? _KindOf(GenericNameSyntax name) =>
        name.Identifier.ValueText switch
        {
            "AddRequestHandler" => HostFactKinds.RequestHandled,
            var method when _IsRequestMapping(method) => HostFactKinds.RequestSent,
            _ => null,
        };

    // Each type argument is a use of its own, because one call may add several modules.
    private static bool _IsAddedModule(TypeSyntax type) =>
        type.Parent is TypeArgumentListSyntax { Parent: GenericNameSyntax method } arguments
        && method.Identifier.ValueText switch
        {
            // It maps the endpoints of a module and does not add it.
            "MapEndpoints" => false,
            "AddModule" when arguments.Arguments.Count == 1 => true,
            // A wrapper of the application, such as AddFeature<Reports.AppModule>().
            _ => _IsModuleName(type) && _IsMethod(method),
        };

    // ILogger<Reports.AppModule> and Cache<Reports.AppModule>.Clear() name a type. A method is called or handed over.
    private static bool _IsMethod(GenericNameSyntax name)
    {
        ExpressionSyntax expression = name.Parent switch
        {
            MemberAccessExpressionSyntax access when access.Name == name => access,
            MemberBindingExpressionSyntax binding => binding,
            _ => name,
        };

        return expression.Parent is InvocationExpressionSyntax or ArgumentSyntax;
    }

    private static bool _IsModuleName(TypeSyntax type) =>
        string.Equals(SyntaxNames.LastPartOf(type), ModuleSource.ClassName, StringComparison.Ordinal);

    // MapPostRequest<TRequest, TResponse> and its siblings, such as MapPutRequestFromParameters, send what the route
    // receives. A method of the application with such a name counts only when it takes a request too.
    private static bool _IsRequestMapping(string method) =>
        method.StartsWith("Map", StringComparison.Ordinal)
        && (
            method.EndsWith("Request", StringComparison.Ordinal)
            || method.EndsWith("RequestFromParameters", StringComparison.Ordinal)
        );

    private static bool _IsSend(InvocationExpressionSyntax call) =>
        SyntaxNames.MethodOf(call)?.Identifier.ValueText switch
        {
            "Send" or "DispatchAsync" or "DispatchCreatedAsync" or "DispatchAcceptedAsync" => true,
            // The controller base sends the request it gets. The same names elsewhere build a response.
            "Ok" or "NoContent" => call.Expression
                is SimpleNameSyntax
                    or MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax or BaseExpressionSyntax },
            _ => false,
        };

    // IRuntimeSubscriber.SubscribeAsync(topic, ...) and ConfigureMessaging(messaging => messaging.Message(topic, ...)).
    private static string? _TopicUseOf(InvocationExpressionSyntax call) =>
        SyntaxNames.MethodOf(call)?.Identifier.ValueText switch
        {
            "SubscribeAsync" => HostFactKinds.MessageSubscribed,
            "Message" => HostFactKinds.MessageDeclared,
            _ => null,
        };

    private static ProjectUse? _ParseTopicUse(
        SemanticModel model,
        InvocationExpressionSyntax call,
        string kind,
        CancellationToken cancellationToken
    )
    {
        foreach (var argument in call.ArgumentList.Arguments)
        {
            for (
                var type = _TypeOf(model, argument.Expression, cancellationToken) as INamedTypeSymbol;
                type is not null;
                type = type.BaseType
            )
            {
                if (
                    type is { Name: "Topic", TypeArguments.Length: 1, ContainingType: null }
                    && string.Equals(
                        type.ContainingNamespace.ToDisplayString(),
                        "Headless.Messaging",
                        StringComparison.Ordinal
                    )
                )
                {
                    // A wrapper such as Subscribe<T>(Topic<T> topic) gets its messages from its callers. The parameter of a
                    // method does not resolve, and neither does a type that another generator writes.
                    return _HasTypeParameter(type) || UnresolvedDependency.HasErrorType(type)
                        ? new ProjectUse(kind, RoleTypeNames.Of(type.ConstructUnboundGenericType()))
                        : _Use(kind, type.TypeArguments[0], model.Compilation);
                }
            }
        }

        return null;
    }

    private static bool _HasTypeParameter(ITypeSymbol type) =>
        type switch
        {
            ITypeParameterSymbol => true,
            IArrayTypeSymbol array => _HasTypeParameter(array.ElementType),
            INamedTypeSymbol named => named.TypeArguments.Any(_HasTypeParameter),
            _ => false,
        };

    private static ProjectUse? _ParseSend(
        SemanticModel model,
        InvocationExpressionSyntax call,
        CancellationToken cancellationToken
    )
    {
        if (_RequestContract(model.Compilation) is null)
        {
            return null;
        }

        foreach (var argument in call.ArgumentList.Arguments)
        {
            if (_Sent(_TypeOf(model, argument.Expression, cancellationToken), model.Compilation) is { } use)
            {
                return use;
            }
        }

        return null;
    }

    // Most sends name the type of the request right there or in a parameter, and need no binding of the method around.
    private static ITypeSymbol? _TypeOf(
        SemanticModel model,
        ExpressionSyntax expression,
        CancellationToken cancellationToken
    ) =>
        expression switch
        {
            LiteralExpressionSyntax or AnonymousFunctionExpressionSyntax => null,
            ParenthesizedExpressionSyntax parenthesized => _TypeOf(model, parenthesized.Expression, cancellationToken),
            WithExpressionSyntax copy => _TypeOf(model, copy.Expression, cancellationToken),
            ObjectCreationExpressionSyntax creation => SyntaxNames.Bind(model, creation.Type),
            IdentifierNameSyntax name when _ParameterTypeOf(name) is { } type => SyntaxNames.Bind(model, type),
            _ => model.GetTypeInfo(expression, cancellationToken).Type,
        };

    // Only the innermost function counts. C# lets no local in it hide its own parameter, but a parameter of a function
    // further out may be hidden by a lambda or a local in between.
    private static TypeSyntax? _ParameterTypeOf(IdentifierNameSyntax name)
    {
        var function = name.Ancestors()
            .FirstOrDefault(node =>
                node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or MemberDeclarationSyntax
            );
        var parameters = function switch
        {
            ParenthesizedLambdaExpressionSyntax lambda => lambda.ParameterList,
            LocalFunctionStatementSyntax local => local.ParameterList,
            BaseMethodDeclarationSyntax method => method.ParameterList,
            _ => null,
        };

        return parameters
            ?.Parameters.FirstOrDefault(parameter =>
                string.Equals(parameter.Identifier.ValueText, name.Identifier.ValueText, StringComparison.Ordinal)
            )
            ?.Type;
    }

    private static ProjectUse? _Sent(ITypeSymbol? type, Compilation compilation) =>
        // Behind an interface, a base class, or a type parameter is another request that this place does not name.
        type is INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct, IsAbstract: false } request
        && _RequestContract(compilation) is { } contract
        && request.AllInterfaces.Contains(contract, SymbolEqualityComparer.Default)
            ? _Use(HostFactKinds.RequestSent, request, compilation)
            : null;

    private static INamedTypeSymbol? _RequestContract(Compilation compilation) =>
        compilation.GetTypeByMetadataName(_Mediator + ".IBaseRequest");

    private static ProjectUse? _Use(string kind, ITypeSymbol? type, Compilation compilation) =>
        type is not null && _CanWrite(type, compilation) ? new ProjectUse(kind, RoleTypeNames.Of(type)) : null;

    /// <summary>Whether generated code can write <see langword="typeof"/> of <paramref name="type"/> after <c>global::</c>.</summary>
    private static bool _CanWrite(ITypeSymbol type, Compilation compilation) =>
        GeneratedCodeAccessibility.IsAccessible(type)
        && !UnresolvedDependency.HasErrorType(type)
        && HostType.UnreachablePartOf(type, compilation) is null;

    private static ProjectUse? _ParseModule(SemanticModel model, TypeSyntax syntax)
    {
        var type = SyntaxNames.Bind(model, syntax);

        if (type is null or IErrorTypeSymbol)
        {
            // The name behind an alias is the one of the error, so using Own = Orders.AppModule counts too.
            return _IsModuleName(syntax) || type?.Name is ModuleSource.ClassName
                ? new ProjectUse(HostFactKinds.ModuleAdded, TypeName: null, IsOwnModule: true)
                : null;
        }

        if (
            !type.AllInterfaces.Any(_IsModuleContract)
            || _Use(HostFactKinds.ModuleAdded, type, model.Compilation) is not { } use
        )
        {
            return null;
        }

        return use with
        {
            IsOwnModule =
                syntax is IdentifierNameSyntax { Identifier.ValueText: ModuleSource.ClassName }
                && _IsHiddenByOwnModule(type, model, syntax.SpanStart),
        };
    }

    private static bool _IsModuleContract(INamedTypeSymbol type) =>
        type is { Name: "IModule", ContainingType: null }
        && string.Equals(type.ContainingNamespace.ToDisplayString(), "Headless.Hosting", StringComparison.Ordinal);

    // A name binds to the innermost namespace that holds it. In the namespace of the project's own module, or in one
    // inside it, that is the own module, unless the found one is in a namespace between the two.
    private static bool _IsHiddenByOwnModule(ITypeSymbol found, SemanticModel model, int position)
    {
        var own = NamespaceName.From(model.Compilation.AssemblyName ?? "");
        var isInsideOwn = false;
        var enclosing = model.GetEnclosingSymbol(position);

        for (
            var scope = enclosing as INamespaceSymbol ?? enclosing?.ContainingNamespace;
            scope is { IsGlobalNamespace: false };
            scope = scope.ContainingNamespace
        )
        {
            if (SymbolEqualityComparer.Default.Equals(scope, found.ContainingNamespace) && !isInsideOwn)
            {
                return false;
            }

            isInsideOwn |= string.Equals(scope.ToDisplayString(), own, StringComparison.Ordinal);
        }

        return isInsideOwn;
    }
}
