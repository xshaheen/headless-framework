// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Registrations;
using Headless.SourceGenerators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Headless.Modules.SourceGenerator.Messaging;

/// <summary>
/// Turns one <c>[BusConsumer]</c> or <c>[QueueConsumer]</c> class into a <see cref="ConsumerResult"/>. All semantic
/// work for a consumer happens here, so the result is the only thing a later step sees.
/// </summary>
internal static class ConsumerParser
{
    public static bool IsCandidate(SyntaxNode node, CancellationToken _) =>
        node is ClassDeclarationSyntax or RecordDeclarationSyntax;

    public static ConsumerResult? ParseBus(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken
    ) => _Parse(context, ConsumerLane.Bus, cancellationToken);

    public static ConsumerResult? ParseQueue(
        GeneratorAttributeSyntaxContext context,
        CancellationToken cancellationToken
    ) => _Parse(context, ConsumerLane.Queue, cancellationToken);

    private static ConsumerResult? _Parse(
        GeneratorAttributeSyntaxContext context,
        ConsumerLane lane,
        CancellationToken cancellationToken
    )
    {
        if (
            context.TargetNode is not TypeDeclarationSyntax declaration
            || context.TargetSymbol is not INamedTypeSymbol { TypeKind: TypeKind.Class } classSymbol
            || context.Attributes.IsEmpty
        )
        {
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var attribute = context.Attributes[0];
        var compilation = context.SemanticModel.Compilation;
        var diagnostics = new List<DiagnosticInfo>();
        var classIdentifier = declaration.Identifier;
        var attributeLocation = attribute.ApplicationSyntaxReference is { } syntaxReference
            ? syntaxReference.SyntaxTree.GetLocation(syntaxReference.Span)
            : classIdentifier.GetLocation();
        var typeName = _Name(classSymbol);

        ConsumerValidator.ValidateClass(classSymbol, classIdentifier, diagnostics);
        var constructors = new ClassConstructors(classSymbol, compilation, cancellationToken);
        if (UnresolvedDependency.Find(classSymbol, constructors, cancellationToken) is { } unresolved)
        {
            diagnostics.Add(unresolved);
        }

        var messageTypes = _ResolveMessageTypes(compilation, classSymbol);
        var batchMessageTypes = _ResolveBatchMessageTypes(compilation, classSymbol);
        var responders = _ResolveResponders(compilation, classSymbol);
        if (messageTypes.Count == 0 && batchMessageTypes.Count == 0 && responders.Count == 0)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.MissingConsumeInterface,
                    attributeLocation,
                    classSymbol.Name
                )
            );
        }

        ConsumerValidator.ValidateConsumeShape(
            consumesMessages: messageTypes.Count > 0 || responders.Count > 0,
            consumesBatches: batchMessageTypes.Count > 0,
            classSymbol.Name,
            attributeLocation,
            diagnostics
        );
        _ValidateResponders(
            lane,
            classSymbol,
            messageTypes,
            batchMessageTypes,
            responders,
            attributeLocation,
            diagnostics
        );

        var handledTypes = messageTypes
            .Concat(batchMessageTypes)
            .Concat(responders.SelectMany(responder => new[] { responder.Request, responder.Response }))
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var messageType in handledTypes.Where(type => !_IsAccessibleToGeneratedCode(compilation, type)))
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.InaccessibleConsumer,
                    attributeLocation,
                    messageType.ToDisplayString(),
                    classSymbol.Name
                )
            );
        }

        var values = ConsumerAttributeValues.Read(attribute);
        ConsumerValidator.ValidateAttribute(values.Identity, classSymbol.Name, attributeLocation, diagnostics);

        // The hook only runs for a process-local subscription, so on any other consumer it is dead code.
        var everyInstance = lane == ConsumerLane.Bus && values.EveryInstance;
        var implementsSubscriptionHook = HandlerSymbols.Implements(
            compilation,
            classSymbol,
            SourceGeneratorConstants.SubscriptionHookMetadataName
        );
        if (!everyInstance && implementsSubscriptionHook)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.SubscriptionHookWithoutEveryInstance,
                    attributeLocation,
                    classSymbol.Name
                )
            );
        }

        if (values.FailurePolicy is { } failurePolicy)
        {
            // Every-instance deliveries are at most once and never stored, so a policy there would be declared but inert.
            if (everyInstance)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        DiagnosticDescriptors.FailurePolicyOnEveryInstance,
                        attributeLocation,
                        classSymbol.Name
                    )
                );
            }

            ConsumerValidator.ValidateFailurePolicy(
                compilation,
                failurePolicy,
                classSymbol.Name,
                attributeLocation,
                diagnostics
            );
        }

        var messageTypeNames = _SortedNames(messageTypes);
        var responderModels = responders
            .Select(responder => new ResponderModel(_Name(responder.Request), _Name(responder.Response)))
            .Distinct()
            .OrderBy(responder => responder.RequestTypeName, StringComparer.Ordinal)
            .ThenBy(responder => responder.ResponseTypeName, StringComparer.Ordinal)
            .ToEquatableArray();

        var consumer = diagnostics.Exists(diagnostic =>
            diagnostic.Descriptor.DefaultSeverity == DiagnosticSeverity.Error
        )
            ? null
            : new ConsumerModel(
                typeName,
                classSymbol.ToDisplayString(),
                lane,
                values.Identity!,
                everyInstance,
                messageTypeNames,
                _SortedNames(batchMessageTypes),
                responderModels,
                HandlerSymbols.GetDisposal(compilation, classSymbol),
                HandlerSymbols.Implements(
                    compilation,
                    classSymbol,
                    SourceGeneratorConstants.ConsumerLifecycleMetadataName
                ),
                // A batch registration takes no subscription hook, and an every-instance batch consumer is refused at
                // startup, so only a single-message class gets the generated call.
                everyInstance && implementsSubscriptionHook && messageTypes.Count > 0,
                values.FailurePolicy?.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                _HasSingleActivationConstructor(compilation, constructors)
            );

        return new(
            consumer,
            lane,
            typeName,
            values.Identity,
            _SortedNames(
                messageTypes.Concat(batchMessageTypes).Concat(responders.Select(responder => responder.Request))
            ),
            LocationInfo.From(attributeLocation),
            diagnostics.ToEquatableArray()
        );
    }

    // ActivatorUtilities only considers public instance constructors; an implicit default constructor counts as one.
    private static bool _HasSingleActivationConstructor(Compilation compilation, ClassConstructors constructors)
    {
        var called = constructors.Public.ToList();

        if (called.Count == 1)
        {
            return true;
        }

        var preferredAttribute = compilation.GetTypeByMetadataName(
            SourceGeneratorConstants.ActivatorUtilitiesConstructorAttributeMetadataName
        );

        return preferredAttribute is not null
            && called
                .Where(constructor =>
                    constructor.Symbol is { } symbol
                    && symbol
                        .GetAttributes()
                        .Any(attribute =>
                            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, preferredAttribute)
                        )
                )
                .Take(2)
                .Count() == 1;
    }

    /// <summary>The <c>T</c> of every <c>IConsume&lt;T&gt;</c> the class implements, directly or through a base type.</summary>
    private static List<ITypeSymbol> _ResolveMessageTypes(Compilation compilation, INamedTypeSymbol classSymbol)
    {
        return
        [
            .. _ImplementedInterfaces(compilation, classSymbol, SourceGeneratorConstants.ConsumeInterfaceMetadataName)
                .Select(type => type.TypeArguments[0]),
        ];
    }

    /// <summary>
    /// The <c>T</c> of every <c>IConsumeBatch&lt;T&gt;</c> the class implements, directly or through a base type.
    /// </summary>
    private static List<ITypeSymbol> _ResolveBatchMessageTypes(Compilation compilation, INamedTypeSymbol classSymbol)
    {
        return
        [
            .. _ImplementedInterfaces(
                    compilation,
                    classSymbol,
                    SourceGeneratorConstants.ConsumeBatchInterfaceMetadataName
                )
                .Select(type => type.TypeArguments[0]),
        ];
    }

    /// <summary>
    /// The request and response of every <c>IRespond&lt;TRequest, TResponse&gt;</c> the class implements, directly or through
    /// a base type.
    /// </summary>
    private static List<(ITypeSymbol Request, ITypeSymbol Response)> _ResolveResponders(
        Compilation compilation,
        INamedTypeSymbol classSymbol
    )
    {
        return
        [
            .. _ImplementedInterfaces(compilation, classSymbol, SourceGeneratorConstants.RespondInterfaceMetadataName)
                .Select(type => (type.TypeArguments[0], type.TypeArguments[1])),
        ];
    }

    /// <summary>
    /// Every construction of the generic interface <paramref name="metadataName"/> the class implements, directly or
    /// through a base type; none when the compilation does not reference the interface.
    /// </summary>
    private static IEnumerable<INamedTypeSymbol> _ImplementedInterfaces(
        Compilation compilation,
        INamedTypeSymbol classSymbol,
        string metadataName
    )
    {
        var definition = compilation.GetTypeByMetadataName(metadataName);
        if (definition is null)
        {
            return [];
        }

        return classSymbol.AllInterfaces.Where(type =>
            SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, definition)
        );
    }

    /// <summary>
    /// The per-class responder rules: a responder answers one caller, so it is a Queue consumer; a message reaches a class
    /// either as a consumed message or as a request, never both; and a request has one response type.
    /// </summary>
    private static void _ValidateResponders(
        ConsumerLane lane,
        INamedTypeSymbol classSymbol,
        List<ITypeSymbol> messageTypes,
        List<ITypeSymbol> batchMessageTypes,
        List<(ITypeSymbol Request, ITypeSymbol Response)> responders,
        Location attributeLocation,
        List<DiagnosticInfo> diagnostics
    )
    {
        if (responders.Count == 0)
        {
            return;
        }

        if (lane == ConsumerLane.Bus)
        {
            diagnostics.Add(
                DiagnosticInfo.Create(DiagnosticDescriptors.ResponderOnBusLane, attributeLocation, classSymbol.Name)
            );
        }

        var consumed = new HashSet<string>(
            messageTypes.Concat(batchMessageTypes).Select(_Name),
            StringComparer.Ordinal
        );
        foreach (
            var request in responders
                .Select(responder => _Name(responder.Request))
                .Distinct(StringComparer.Ordinal)
                .Where(consumed.Contains)
                .OrderBy(name => name, StringComparer.Ordinal)
        )
        {
            diagnostics.Add(
                DiagnosticInfo.Create(
                    DiagnosticDescriptors.ConsumerAndResponderForOneMessage,
                    attributeLocation,
                    classSymbol.Name,
                    _DisplayName(request)
                )
            );
        }

        foreach (
            var group in responders
                .GroupBy(responder => _Name(responder.Request), StringComparer.Ordinal)
                .OrderBy(group => group.Key, StringComparer.Ordinal)
        )
        {
            var responses = group
                .Select(responder => _Name(responder.Response))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(name => name, StringComparer.Ordinal)
                .Select(_DisplayName)
                .ToList();
            if (responses.Count > 1)
            {
                diagnostics.Add(
                    DiagnosticInfo.Create(
                        DiagnosticDescriptors.MultipleResponseTypes,
                        attributeLocation,
                        classSymbol.Name,
                        _DisplayName(group.Key),
                        string.Join(", ", responses)
                    )
                );
            }
        }
    }

    private static bool _IsAccessibleToGeneratedCode(Compilation compilation, ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                return _IsAccessibleToGeneratedCode(compilation, array.ElementType);
            case INamedTypeSymbol named:
                for (INamedTypeSymbol? current = named; current is not null; current = current.ContainingType)
                {
                    if (
                        !GeneratedCodeAccessibility.IsAccessible(current)
                        || !compilation.IsSymbolAccessibleWithin(current, compilation.Assembly)
                    )
                    {
                        return false;
                    }

                    if (current.TypeArguments.Any(argument => !_IsAccessibleToGeneratedCode(compilation, argument)))
                    {
                        return false;
                    }
                }

                return true;
            default:
                return false;
        }
    }

    private static string _Name(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private static string _DisplayName(string fullyQualifiedName) =>
        fullyQualifiedName.Replace("global::", string.Empty);

    private static EquatableArray<string> _SortedNames(IEnumerable<ITypeSymbol> types) =>
        types
            .Select(_Name)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToEquatableArray();

    /// <summary>The values of one consumer attribute application, read without interpreting them.</summary>
    /// <remarks>
    /// The policy symbol never leaves the parser: the model keeps only its name, so incremental caching compares values.
    /// </remarks>
    private readonly record struct ConsumerAttributeValues(
        string? Identity,
        bool EveryInstance,
        ITypeSymbol? FailurePolicy
    )
    {
        public static ConsumerAttributeValues Read(AttributeData attribute)
        {
            var identity =
                attribute.ConstructorArguments.Length > 0 ? attribute.ConstructorArguments[0].Value as string : null;
            var everyInstance = false;
            ITypeSymbol? failurePolicy = null;

            foreach (var named in attribute.NamedArguments)
            {
                if (
                    string.Equals(named.Key, "EveryInstance", StringComparison.Ordinal)
                    && named.Value.Value is bool value
                )
                {
                    everyInstance = value;
                }
                else if (
                    string.Equals(named.Key, "FailurePolicy", StringComparison.Ordinal)
                    && named.Value.Value is ITypeSymbol { TypeKind: not TypeKind.Error } policy
                )
                {
                    // An unresolved type is already a compiler error at the attribute, so it is not reported again.
                    failurePolicy = policy;
                }
            }

            return new(identity, everyInstance, failurePolicy);
        }
    }
}
