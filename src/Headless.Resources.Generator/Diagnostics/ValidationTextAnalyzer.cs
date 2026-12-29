// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Headless.Resources.Generator.Parsing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Headless.Resources.Generator.Diagnostics;

/// <summary>
/// Reports <c>HRESX101</c>: text written into <c>WithMessage</c> by a rule that validates a request, in a project whose
/// catalog has two or more languages.
/// </summary>
/// <remarks>
/// A validator of options or of configuration has the same shape, and its text is for the person who runs the host, so only
/// the validators of <c>Headless.Mediator</c> requests count, with the rules and the validators they use. What a shared
/// rule is used for is known at the end of the compilation, so the rule reports there.
/// </remarks>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ValidationTextAnalyzer : DiagnosticAnalyzer
{
    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } =
    [DiagnosticDescriptors.ValidationTextLiteral];

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(static startContext =>
        {
            var compilation = startContext.Compilation;

            if (
                compilation.GetTypeByMetadataName("FluentValidation.IValidator`1") is { } validator
                && compilation.GetTypeByMetadataName("Headless.Mediator.IBaseRequest") is { } request
                && _HasCatalogInTwoLanguages(startContext.Options)
            )
            {
                var rules = new Rules(compilation.Assembly, validator, request);
                startContext.RegisterOperationAction(rules.Add, OperationKind.Invocation, OperationKind.ObjectCreation);
                startContext.RegisterSymbolAction(rules.AddRequestValidator, SymbolKind.NamedType);
                startContext.RegisterCompilationEndAction(rules.Report);
            }
        });
    }

    private static bool _HasCatalogInTwoLanguages(AnalyzerOptions options)
    {
        var global = ResourceCatalogGenerator.ReadGlobalOptions(options.AnalyzerConfigOptionsProvider);
        var catalogs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var file in options.AdditionalFiles)
        {
            if (ResourceCatalogGenerator.IsCatalog(file, options.AnalyzerConfigOptionsProvider))
            {
                var neutralCulture = ResourceCatalogGenerator.ReadNeutralCulture(
                    file,
                    options.AnalyzerConfigOptionsProvider,
                    global.NeutralCulture
                );
                var (directory, stem, _) = CatalogModelBuilder.SplitFilePath(file.Path, neutralCulture);

                // One file for each language, so the second file of a catalog is its second language.
                if (!catalogs.Add($"{directory}/{stem}"))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>The members of one compilation that write rules, the text they hold, and what they use.</summary>
    private sealed class Rules(IAssemblySymbol assembly, INamedTypeSymbol validator, INamedTypeSymbol request)
    {
        private readonly ConcurrentBag<(ISymbol Member, SyntaxNode Text)> _texts = [];

        /// <summary>Each member with the shared rules it calls and the validators it creates.</summary>
        private readonly ConcurrentBag<(ISymbol Member, ISymbol Used)> _uses = [];

        private readonly ConcurrentBag<INamedTypeSymbol> _requestValidators = [];

        // From the declaration, because a validator that only inherits its rules has no member that writes one.
        public void AddRequestValidator(SymbolAnalysisContext context)
        {
            var type = (INamedTypeSymbol)context.Symbol;

            if (type.TypeKind is TypeKind.Class && _ValidatesRequest(type))
            {
                _requestValidators.Add(type);
            }
        }

        public void Add(OperationAnalysisContext context)
        {
            var member = context.ContainingSymbol.OriginalDefinition;

            if (context.Operation is IObjectCreationOperation { Constructor: { } constructor })
            {
                if (_IsHere(constructor) && _IsValidator(constructor.ContainingType))
                {
                    _uses.Add((member, constructor.ContainingType.OriginalDefinition));
                }

                return;
            }

            var call = (IInvocationOperation)context.Operation;
            var method = call.TargetMethod;

            if (_IsHere(method))
            {
                if (_ValidatorAround(member) is not null || _WritesRules(method))
                {
                    _uses.Add((member, method.OriginalDefinition));
                }
            }
            else if (_IsFluentValidation(method.ContainingType))
            {
                if (
                    string.Equals(method.Name, "WithMessage", StringComparison.Ordinal)
                    && call.Arguments.Length > 0
                    && _TextOf(call.Arguments[call.Arguments.Length - 1].Value) is { } text
                    && !_HasErrorCode(call)
                )
                {
                    _texts.Add((member, text));
                }
                else if (method.Name is "SetValidator" or "Include")
                {
                    _RecordValidatorArguments(member, call);
                }
            }
            else if (
                string.Equals(method.Name, "Add", StringComparison.Ordinal)
                && method.ContainingType
                    is {
                        Name: "PolymorphicValidator",
                        ContainingNamespace:
                        {
                            Name: "Validators",
                            ContainingNamespace:
                            { Name: "FluentValidation", ContainingNamespace.IsGlobalNamespace: true },
                        },
                    }
            )
            {
                _RecordValidatorArguments(member, call);
            }
        }

        public void Report(CompilationAnalysisContext context)
        {
            if (_texts.IsEmpty)
            {
                return;
            }

            var uses = _uses.ToLookup(use => use.Member, use => use.Used, SymbolEqualityComparer.Default);
            var members = _uses
                .Select(use => use.Member)
                .Concat(_texts.Select(text => text.Member))
                .ToLookup(_ValidatorAround, SymbolEqualityComparer.Default);
            var reached = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            var next = new Stack<ISymbol>(_requestValidators);

            while (next.Count > 0)
            {
                var rule = next.Pop();

                if (!reached.Add(rule))
                {
                    continue;
                }

                foreach (var used in uses[rule])
                {
                    next.Push(used);
                }

                if (rule is not INamedTypeSymbol type)
                {
                    continue;
                }

                // A static method of a validator is a shared rule: only its callers run it.
                foreach (
                    var member in members[type]
                        .Where(x => x is not IMethodSymbol { IsStatic: true, MethodKind: MethodKind.Ordinary })
                )
                {
                    next.Push(member);
                }

                if (type.BaseType is { } baseType && _IsHere(baseType))
                {
                    next.Push(baseType.OriginalDefinition);
                }
            }

            foreach (var (member, text) in _texts)
            {
                if (reached.Contains(member))
                {
                    context.ReportDiagnostic(
                        Diagnostic.Create(
                            DiagnosticDescriptors.ValidationTextLiteral,
                            text.GetLocation(),
                            text.ToString()
                        )
                    );
                }
            }
        }

        private bool _IsHere(ISymbol symbol) =>
            SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, assembly);

        private bool _IsValidator(INamedTypeSymbol type) =>
            type.AllInterfaces.Any(item => SymbolEqualityComparer.Default.Equals(item.OriginalDefinition, validator));

        private bool _ValidatesRequest(INamedTypeSymbol type) =>
            type.AllInterfaces.Any(item =>
                SymbolEqualityComparer.Default.Equals(item.OriginalDefinition, validator)
                && item.TypeArguments[0].AllInterfaces.Contains(request, SymbolEqualityComparer.Default)
            );

        private INamedTypeSymbol? _ValidatorAround(ISymbol? member)
        {
            for (var type = member?.ContainingType; type is not null; type = type.ContainingType)
            {
                if (_IsValidator(type))
                {
                    return type.OriginalDefinition;
                }
            }

            return null;
        }

        private static bool _WritesRules(IMethodSymbol method) =>
            _IsFluentValidation(method.ReturnType)
            || method.Parameters.Any(parameter => _IsFluentValidation(parameter.Type));

        private static bool _IsFluentValidation(ITypeSymbol type) =>
            type.ContainingNamespace is { Name: "FluentValidation", ContainingNamespace.IsGlobalNamespace: true };

        private void _RecordValidatorArguments(ISymbol member, IInvocationOperation call)
        {
            foreach (var argument in call.Arguments)
            {
                _RecordValidatorsFromOperation(member, argument.Value);
            }
        }

        private void _RecordValidatorsFromOperation(ISymbol member, IOperation value)
        {
            while (value is IConversionOperation or IDelegateCreationOperation)
            {
                value = value is IConversionOperation conversion
                    ? conversion.Operand
                    : ((IDelegateCreationOperation)value).Target;
            }

            if (value.Type is INamedTypeSymbol type && _IsHere(type) && _IsValidator(type))
            {
                _uses.Add((member, type.OriginalDefinition));
                return;
            }

            if (value is IAnonymousFunctionOperation lambda)
            {
                foreach (var result in lambda.Body.Descendants().OfType<IReturnOperation>())
                {
                    if (ReferenceEquals(_FunctionAround(result), lambda) && result.ReturnedValue is { } returned)
                    {
                        _RecordValidatorsFromOperation(member, returned);
                    }
                }
            }
        }

        /// <summary>
        /// Whether the options of the same rule set an error code, by which an <c>IErrorDescriptionLocalizer</c> can
        /// translate the message.
        /// </summary>
        private static bool _HasErrorCode(IInvocationOperation message)
        {
            for (IOperation? before = message; _AsOption(before) is { } option; before = option.Arguments[0].Value)
            {
                if (_SetsErrorCode(option))
                {
                    return true;
                }
            }

            for (var after = message.Parent; after is not null; after = after.Parent)
            {
                if (after is IArgumentOperation or IConversionOperation)
                {
                    continue;
                }

                if (_AsOption(after) is not { } option)
                {
                    return false;
                }

                if (_SetsErrorCode(option))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>The call, when it sets an option of the rule it is called on instead of adding a rule.</summary>
        private static IInvocationOperation? _AsOption(IOperation? operation)
        {
            while (operation is IConversionOperation conversion)
            {
                operation = conversion.Operand;
            }

            return
                operation is IInvocationOperation { Arguments.Length: > 0 } call
                && call.TargetMethod.ContainingType.Name is "DefaultValidatorOptions"
                && _IsFluentValidation(call.TargetMethod.ContainingType)
                ? call
                : null;
        }

        private static bool _SetsErrorCode(IInvocationOperation option) => option.TargetMethod.Name is "WithErrorCode";

        private static SyntaxNode? _TextOf(IOperation value)
        {
            while (value is IConversionOperation or IDelegateCreationOperation or IParenthesizedOperation)
            {
                value = value switch
                {
                    IConversionOperation conversion => conversion.Operand,
                    IDelegateCreationOperation delegateCreation => delegateCreation.Target,
                    IParenthesizedOperation parenthesized => parenthesized.Operand,
                    _ => value,
                };
            }

            if (value is IAnonymousFunctionOperation lambda)
            {
                return lambda
                    .Body.Descendants()
                    .OfType<IReturnOperation>()
                    .Where(result => ReferenceEquals(_FunctionAround(result), lambda))
                    .Select(result => result.ReturnedValue is { } returned ? _TextOf(returned) : null)
                    .FirstOrDefault(text => text is not null);
            }

            if (value is { ConstantValue: { HasValue: true, Value: string constantText } })
            {
                return _HasWords(constantText) ? value.Syntax : null;
            }

            return value switch
            {
                IInterpolatedStringOperation interpolated
                    when interpolated
                        .Parts.OfType<IInterpolatedStringTextOperation>()
                        .Any(part => _HasWords(part.Text)) => value.Syntax,
                IInterpolatedStringAdditionOperation interpolatedAdd
                    when _TextOf(interpolatedAdd.Left) is not null || _TextOf(interpolatedAdd.Right) is not null =>
                    value.Syntax,
                IBinaryOperation { OperatorKind: BinaryOperatorKind.Add } binary
                    when _TextOf(binary.LeftOperand) is not null || _TextOf(binary.RightOperand) is not null =>
                    value.Syntax,
                IConditionalOperation conditional => _TextOf(conditional.WhenTrue)
                    ?? (conditional.WhenFalse is not null ? _TextOf(conditional.WhenFalse) : null),
                ICoalesceOperation coalesce => _TextOf(coalesce.Value) ?? _TextOf(coalesce.WhenNull),
                ISwitchExpressionOperation switchExpr => switchExpr
                    .Arms.Select(arm => _TextOf(arm.Value))
                    .FirstOrDefault(text => text is not null),
                _ => null,
            };
        }

        private static IOperation? _FunctionAround(IOperation operation)
        {
            var parent = operation.Parent;

            while (parent is not (null or IAnonymousFunctionOperation or ILocalFunctionOperation))
            {
                parent = parent.Parent;
            }

            return parent;
        }

        private static bool _HasWords(IOperation text) =>
            text.ConstantValue is { HasValue: true, Value: string value } && _HasWords(value);

        // A template of placeholders and punctuation, such as "{PropertyName}: {PropertyValue}", reads the same everywhere.
        private static bool _HasWords(string text)
        {
            var isPlaceholder = false;

            foreach (var character in text)
            {
                if (character is '{' or '}')
                {
                    isPlaceholder = character is '{';
                }
                else if (!isPlaceholder && char.IsLetter(character))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
