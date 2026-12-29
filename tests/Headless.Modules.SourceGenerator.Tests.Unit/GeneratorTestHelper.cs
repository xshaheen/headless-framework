// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using FluentValidation;
using Headless.Api;
using Headless.Domain;
using Headless.Features;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Mediator;
using Headless.Messaging;
using Headless.Modules.SourceGenerator;
using Headless.Permissions;
using Headless.Reliability;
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
    // Platform assemblies plus the explicit contracts each section compiles against, never whatever other tests happened
    // to load into the AppDomain, so every compilation test is independent of test execution order.
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        _CreateReferences(
            typeof(IModule).Assembly,
            typeof(IServiceCollection).Assembly,
            typeof(ServiceCollection).Assembly,
            typeof(IEndpointGroup).Assembly,
            typeof(IRequest).Assembly,
            typeof(IDomainEventDispatcher).Assembly,
            typeof(IEndpointRouteBuilder).Assembly,
            typeof(IEndpointConventionBuilder).Assembly,
            typeof(EndpointRouteBuilderExtensions).Assembly,
            typeof(RouteData).Assembly,
            typeof(JobAttribute).Assembly,
            typeof(BusConsumerAttribute).Assembly,
            // Generated Messaging and Jobs modules bind to catalog members whose signatures reference FailurePolicy.
            typeof(FailurePolicy).Assembly,
            typeof(IValidator<>).Assembly,
            typeof(IPermissionDefinitionProvider).Assembly,
            typeof(ISettingDefinitionProvider).Assembly,
            typeof(IFeatureDefinitionProvider).Assembly,
            typeof(FromServicesAttribute).Assembly,
            typeof(GeneratorTestHelper).Assembly
        )
    );

    /// <summary>The shared framework assemblies every .NET compilation resolves against.</summary>
    public static IEnumerable<string> PlatformAssemblyPaths() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(static path =>
                Path.GetFileName(path) is { } fileName
                && (
                    fileName.StartsWith("System.", StringComparison.Ordinal)
                    || fileName is "mscorlib.dll" or "netstandard.dll" or "Microsoft.CSharp.dll"
                )
            );

    private static ImmutableArray<MetadataReference> _CreateReferences(params Assembly[] assemblies) =>
        [
            .. PlatformAssemblyPaths()
                .Concat(assemblies.Select(static assembly => assembly.Location))
                .Distinct(StringComparer.Ordinal)
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];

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
        AppModuleGenerator? generator = null,
        string? property = "true"
    ) =>
        CSharpGeneratorDriver
            .Create(
                [(generator ?? new AppModuleGenerator()).AsSourceGenerator()],
                parseOptions: GeneratorCompilation.ParseOptions,
                optionsProvider: Options(property)
            )
            .RunGeneratorsAndUpdateCompilation(compilation, out outputCompilation, out _);

    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyCollection<(string Path, string Source)> sources
    ) => GeneratorCompilation.Create(assemblyName, sources, _References.Value);

    /// <summary>
    /// What the compiler hands the generator for <c>GenerateHeadlessAppModule</c> and for the properties in
    /// <paramref name="isTrue"/>, which the project sets to <see langword="true"/>.
    /// </summary>
    public static AnalyzerConfigOptionsProvider Options(string? property, params string[] isTrue) =>
        new PropertyOptionsProvider(property, isTrue);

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
        var lines = Source(driver, "AppModule.Facts.g.cs").Split('\n').Select(line => line.Trim()).ToList();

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

    private sealed class PropertyOptionsProvider(string? property, string[] isTrue) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new PropertyOptions(property, isTrue);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class PropertyOptions(string? property, string[] isTrue) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value =
                string.Equals(key, "build_property.GenerateHeadlessAppModule", StringComparison.Ordinal) ? property
                : isTrue.Any(name => string.Equals(key, "build_property." + name, StringComparison.Ordinal)) ? "true"
                : null;

            return value is not null;
        }
    }
}
