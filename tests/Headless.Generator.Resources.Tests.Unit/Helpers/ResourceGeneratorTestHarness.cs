// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using FluentValidation;
using Headless.Api;
using Headless.Generator.Resources;
using Headless.Generator.Resources.Diagnostics;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Tests.Helpers;

internal static class ResourceGeneratorTestHarness
{
    internal static Lazy<ImmutableArray<MetadataReference>> References { get; } =
        new(() =>
            GeneratorCompilation.LoadedAssemblyReferences(
                typeof(Error).Assembly,
                typeof(IErrorDescriptionLocalizer).Assembly,
                typeof(HeadlessWireContract).Assembly,
                typeof(IRequest).Assembly,
                typeof(IValidator).Assembly,
                typeof(ResourceCatalogGenerator).Assembly
            )
        );

    internal static ImmutableArray<MetadataReference> MinimalReferencesWithoutPrimitives()
    {
        var primitivesLocation = typeof(Error).Assembly.Location;
        var apiAbstractionsLocation = typeof(IErrorDescriptionLocalizer).Assembly.Location;
        var apiLocation = typeof(HeadlessWireContract).Assembly.Location;

        return
        [
            .. References.Value.Where(r =>
                r is not PortableExecutableReference pe
                || (
                    !string.Equals(pe.FilePath, primitivesLocation, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(pe.FilePath, apiAbstractionsLocation, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(pe.FilePath, apiLocation, StringComparison.OrdinalIgnoreCase)
                )
            ),
        ];
    }

    internal static ImmutableArray<MetadataReference> ReferencesWithoutApiAbstractions()
    {
        var apiAbstractionsLocation = typeof(IErrorDescriptionLocalizer).Assembly.Location;
        var apiLocation = typeof(HeadlessWireContract).Assembly.Location;

        return
        [
            .. References.Value.Where(r =>
                r is not PortableExecutableReference pe
                || (
                    !string.Equals(pe.FilePath, apiAbstractionsLocation, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(pe.FilePath, apiLocation, StringComparison.OrdinalIgnoreCase)
                )
            ),
        ];
    }

    internal static (
        GeneratorDriver Driver,
        Compilation OutputCompilation,
        ImmutableArray<Diagnostic> GeneratorDiagnostics
    ) RunGenerator(
        IEnumerable<(string Path, string Content)> additionalFiles,
        IEnumerable<(string Path, string Source)>? csharpSources = null,
        Dictionary<string, string>? globalOptions = null,
        Dictionary<string, Dictionary<string, string>>? perFileMetadata = null,
        ImmutableArray<MetadataReference>? references = null,
        string assemblyName = "TestApp"
    )
    {
        var compilation = GeneratorCompilation.Create(
            assemblyName,
            csharpSources ?? [],
            references ?? References.Value
        );

        var texts = additionalFiles
            .Select(f => (AdditionalText)new InMemoryAdditionalText(f.Path, f.Content))
            .ToImmutableArray();
        var optionsProvider = new InMemoryAnalyzerConfigOptionsProvider(globalOptions ?? [], perFileMetadata ?? []);

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new ResourceCatalogGenerator().AsSourceGenerator()],
            additionalTexts: texts,
            parseOptions: GeneratorCompilation.ParseOptions,
            optionsProvider: optionsProvider
        );

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var diagnostics);
        return (driver, outputCompilation, diagnostics);
    }

    internal static LoadedGeneratedAssembly CompileAndLoad(
        IEnumerable<(string Path, string Content)> additionalFiles,
        IEnumerable<(string Path, string Source)>? csharpSources = null,
        Dictionary<string, string>? globalOptions = null,
        Dictionary<string, Dictionary<string, string>>? perFileMetadata = null,
        string assemblyName = "TestApp.Runtime"
    )
    {
        var (_, outputCompilation, genDiagnostics) = RunGenerator(
            additionalFiles,
            csharpSources,
            globalOptions,
            perFileMetadata,
            assemblyName: assemblyName
        );

        genDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        using var ms = new MemoryStream();
        var emitResult = outputCompilation.Emit(ms);
        emitResult
            .Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Should()
            .BeEmpty(
                string.Join(
                    Environment.NewLine,
                    emitResult.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())
                )
            );
        emitResult.Success.Should().BeTrue();

        ms.Position = 0;
        var loadContext = new CollectibleAssemblyLoadContext();
        var assembly = loadContext.LoadFromStream(ms);
        return new LoadedGeneratedAssembly(assembly, loadContext);
    }

    internal static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(
        IEnumerable<(string Path, string Source)> csharpSources,
        IEnumerable<(string Path, string Content)>? additionalFiles = null,
        Dictionary<string, Dictionary<string, string>>? perFileMetadata = null,
        CancellationToken cancellationToken = default
    )
    {
        var files = additionalFiles?.ToList() ?? [];
        var (_, outputCompilation, _) = RunGenerator(files, csharpSources, perFileMetadata: perFileMetadata);
        var options = new AnalyzerOptions(
            [.. files.Select(file => new InMemoryAdditionalText(file.Path, file.Content))],
            new InMemoryAnalyzerConfigOptionsProvider([], perFileMetadata ?? [])
        );
        var withAnalyzers = outputCompilation.WithAnalyzers(
            [new ErrorCodeLiteralAnalyzer(), new ValidationTextAnalyzer()],
            options
        );
        return await withAnalyzers.GetAnalyzerDiagnosticsAsync(cancellationToken);
    }

    internal sealed class InMemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(text, Encoding.UTF8);
    }

    internal sealed class InMemoryAnalyzerConfigOptionsProvider(
        Dictionary<string, string> globalOptions,
        Dictionary<string, Dictionary<string, string>> perFileMetadata
    ) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new MapAnalyzerConfigOptions(globalOptions);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => MapAnalyzerConfigOptions.Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
            perFileMetadata.TryGetValue(textFile.Path, out var map)
                ? new MapAnalyzerConfigOptions(map)
                : MapAnalyzerConfigOptions.Empty;

        private sealed class MapAnalyzerConfigOptions(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public static readonly MapAnalyzerConfigOptions Empty = new([with(StringComparer.Ordinal)]);

            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) =>
                values.TryGetValue(key, out value);
        }
    }

    internal sealed class LoadedGeneratedAssembly(Assembly assembly, AssemblyLoadContext context) : IDisposable
    {
        public Assembly Assembly { get; } = assembly;

        public void Dispose() => context.Unload();
    }

    private sealed class CollectibleAssemblyLoadContext() : AssemblyLoadContext(isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }
}
