// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using FluentValidation;
using Headless.Api;
using Headless.Domain;
using Headless.Features;
using Headless.Generators;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Mediator;
using Headless.Messaging;
using Headless.Modules.Generator;
using Headless.Permissions;
using Headless.Settings;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

internal static class GeneratorTestHelper
{
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(IModule).Assembly,
            typeof(IServiceCollection).Assembly,
            typeof(IEndpointGroup).Assembly,
            typeof(IRequest).Assembly,
            typeof(IDomainEventDispatcher).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly,
            typeof(EndpointRouteBuilderExtensions).Assembly,
            typeof(RouteData).Assembly,
            typeof(JobAttribute).Assembly,
            typeof(Headless.Primitives.Result).Assembly,
            typeof(BusConsumerAttribute).Assembly,
            // Generated messaging and job registrations reference FailurePolicy from Headless.Reliability.Abstractions.
            typeof(Headless.Reliability.FailurePolicy).Assembly,
            typeof(IValidator<>).Assembly,
            typeof(IPermissionDefinitionProvider).Assembly,
            typeof(ISettingDefinitionProvider).Assembly,
            typeof(IFeatureDefinitionProvider).Assembly,
            typeof(FromServicesAttribute).Assembly,
            typeof(HttpClient).Assembly
        )
    );

    /// <summary>
    /// Runs the generator over one source file and returns its own result beside every diagnostic of the compilation that
    /// includes the generated source.
    /// </summary>
    public static GeneratorDriver Run(
        string source,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        string assemblyName = "Orders.Api"
    )
    {
        var driver = Run(CreateCompilation(assemblyName, [(assemblyName + ".cs", source)]), out var outputCompilation);
        compilationDiagnostics = outputCompilation.GetDiagnostics();

        return driver;
    }

    /// <summary>Runs the generator and returns the compilation that includes the generated source.</summary>
    public static GeneratorDriver Run(
        CSharpCompilation compilation,
        out Compilation outputCompilation,
        AppModuleGenerator? generator = null
    ) =>
        CSharpGeneratorDriver
            .Create(
                [(generator ?? new AppModuleGenerator()).AsSourceGenerator()],
                parseOptions: GeneratorCompilation.ParseOptions,
                optionsProvider: Options()
            )
            .RunGeneratorsAndUpdateCompilation(compilation, out outputCompilation, out _);

    /// <param name="assemblyName">The project's assembly name.</param>
    /// <param name="sources">The project's files.</param>
    /// <param name="module">The accessibility of the module the project declares, or empty when it declares none.</param>
    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyCollection<(string Path, string Source)> sources,
        string module = "public"
    ) => DeclareModule(GeneratorCompilation.Create(assemblyName, sources, _References.Value), module);

    /// <summary>
    /// Adds the module most tests declare: <c>AppModule</c> in the namespace of the assembly, in a file of its own after
    /// the project's sources.
    /// </summary>
    public static CSharpCompilation DeclareModule(CSharpCompilation compilation, string accessibility = "public")
    {
        if (accessibility.Length == 0)
        {
            return compilation;
        }

        var source = $"""
            namespace {NamespaceName.From(compilation.AssemblyName!)};

            {accessibility} sealed partial class AppModule : global::Headless.Hosting.IModule;
            """;

        return compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(source, GeneratorCompilation.ParseOptions, "AppModule.cs")
        );
    }

    /// <summary>
    /// What the compiler hands the generator for the properties in <paramref name="isTrue"/>, which the project sets to
    /// <see langword="true"/>.
    /// </summary>
    public static AnalyzerConfigOptionsProvider Options(params string[] isTrue) => new PropertyOptionsProvider(isTrue);

    /// <summary>The text of one generated file, by its hint name.</summary>
    public static string Source(GeneratorDriver driver, string hintName) =>
        driver
            .GetRunResult()
            .Results.Single()
            .GeneratedSources.Single(source => string.Equals(source.HintName, hintName, StringComparison.Ordinal))
            .SourceText.ToString();

    public static IEnumerable<string> HintNames(GeneratorDriver driver) =>
        driver.GetRunResult().Results.Single().GeneratedSources.Select(source => source.HintName);

    /// <summary>Every rule reported: its ID, the source text it points at, and its message.</summary>
    public static IEnumerable<string> Reported(GeneratorDriver driver) =>
        driver
            .GetRunResult()
            .Diagnostics.Select(diagnostic =>
                $"{diagnostic.Id} {diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan)}: {diagnostic.GetMessage(CultureInfo.InvariantCulture)}"
            );

    /// <summary>The facts of one kind, each as an attribute of its own would state it.</summary>
    public static IEnumerable<string> Facts(GeneratorDriver driver, string kind) =>
        Facts(driver).Where(fact => fact.Contains($"ModuleFact(\"{kind}\"", StringComparison.Ordinal));

    /// <summary>Every fact, each as an attribute of its own would state it, so that no test depends on how they are grouped.</summary>
    public static IEnumerable<string> Facts(GeneratorDriver driver)
    {
        const string attribute = "[assembly: global::Headless.Hosting.ModuleFact";
        var file = HintNames(driver).Single(name => name.EndsWith("Facts.g.cs", StringComparison.Ordinal));
        var lines = Source(driver, file).Split('\n').Select(line => line.Trim()).ToList();

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i] is not (attribute + "s(" or attribute + "Pairs("))
            {
                if (lines[i].StartsWith(attribute + "(", StringComparison.Ordinal))
                {
                    yield return lines[i];
                }

                continue;
            }

            var isPair = lines[i].EndsWith("Pairs(", StringComparison.Ordinal);
            var kind = lines[++i];

            while (lines[++i] is not ")]")
            {
                var types = lines[i].TrimEnd(',');

                yield return $"{attribute}({kind} {(isPair ? types.Replace("), typeof(", "), Related = typeof(", StringComparison.Ordinal) : types)})]";
            }
        }
    }

    public static IEnumerable<Diagnostic> Errors(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

    private sealed class PropertyOptionsProvider(string[] isTrue) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new PropertyOptions(isTrue);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class PropertyOptions(string[] isTrue) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value = isTrue.Any(name => string.Equals(key, "build_property." + name, StringComparison.Ordinal))
                ? "true"
                : null;

            return value is not null;
        }
    }
}
