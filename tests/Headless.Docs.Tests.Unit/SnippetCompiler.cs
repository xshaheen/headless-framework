// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Headless.Analyzers;
using Headless.Modules.Generator;
using Headless.Primitives.Generator;
using Headless.Resources.Generator;
using Headless.Resources.Generator.Diagnostics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Tests;

/// <summary>
/// Builds the code blocks of one side of a rule's section as a consumer project would, with the generator or
/// analyzer of the rule's family.
/// </summary>
internal static partial class SnippetCompiler
{
    private const string _ImplicitUsings = """
        global using System;
        global using System.Collections.Generic;
        global using System.IO;
        global using System.Linq;
        global using System.Net.Http;
        global using System.Threading;
        global using System.Threading.Tasks;

        """;

    // Every assembly this test can load, so a snippet of a new rule needs only its project reference above.
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(System.IO.Path.PathSeparator)
                .Select(path => MetadataReference.CreateFromFile(path)),
        ]
    );

    /// <summary>
    /// Returns what the build of <paramref name="blocks"/> reports: the diagnostics of the family's generator or
    /// analyzer, and the compiler's errors. With several C# blocks, each earlier one is a referenced project, which has
    /// the name that a first line such as <c>// Orders.Application/CancelOrder.cs</c> gives it. A <c>Program.cs</c> makes
    /// its project an executable. A project of the module generator that declares no module gets one, as a section shows
    /// the declaration only where its code names the module.
    /// </summary>
    /// <param name="id">The rule the blocks belong to, which picks the family and its usings.</param>
    /// <param name="blocks">The fenced blocks of one side of the section.</param>
    /// <param name="withoutReferences">Assembly names the project does not reference.</param>
    /// <param name="cancellationToken">Cancels the analyzer run.</param>
    public static async Task<BuildResult> BuildAsync(
        string id,
        IReadOnlyList<CodeBlock> blocks,
        IReadOnlyCollection<string> withoutReferences,
        CancellationToken cancellationToken
    )
    {
        var family = _Family(id);
        var sources = blocks.Where(block => string.Equals(block.Language, "csharp", StringComparison.Ordinal)).ToList();

        ImmutableArray<MetadataReference> references =
        [
            .. _References.Value.Where(reference =>
                !withoutReferences.Contains(
                    System.IO.Path.GetFileNameWithoutExtension(reference.Display),
                    StringComparer.Ordinal
                )
            ),
        ];

        for (var i = 0; i < sources.Count - 1; i++)
        {
            references = references.Add(
                _EmitReferencedProject(family, _ProjectOf(sources[i]) ?? $"Referenced{i}", sources[i], references)
            );
        }

        var source = sources.Count > 0 ? sources[^1] : null;
        var compilation = _CreateCompilation(family, _ProjectOf(source) ?? "Consumer", source, references);
        var diagnostics = new List<Diagnostic>();

        if (family.Generator is { } createGenerator)
        {
            GeneratorDriver driver = CSharpGeneratorDriver.Create(
                [createGenerator()],
                additionalTexts: _Catalogs(blocks),
                parseOptions: GeneratorCompilation.ParseOptions,
                optionsProvider: new ConsumerOptionsProvider(_ItemMetadata(blocks), _Properties(blocks))
            );
            driver.RunGeneratorsAndUpdateCompilation(
                compilation,
                out var output,
                out var generatorDiagnostics,
                cancellationToken
            );
            compilation = output;
            diagnostics.AddRange(generatorDiagnostics);
        }

        if (family.Analyzers.Length > 0)
        {
            diagnostics.AddRange(
                await compilation
                    .WithAnalyzers(
                        [.. family.Analyzers.Select(create => create())],
                        new AnalyzerOptions(
                            _Catalogs(blocks),
                            new ConsumerOptionsProvider(_ItemMetadata(blocks), _Properties(blocks))
                        )
                    )
                    .GetAnalyzerDiagnosticsAsync(cancellationToken)
            );
        }

        var compileErrors = compilation
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);

        // A build drops what a pragma suppresses, which the generator driver only marks.
        return new([.. diagnostics.Where(diagnostic => !diagnostic.IsSuppressed)], [.. compileErrors]);
    }

    private static MetadataReference _EmitReferencedProject(
        Family family,
        string assemblyName,
        CodeBlock source,
        ImmutableArray<MetadataReference> references
    )
    {
        var compilation = _CreateCompilation(family, assemblyName, source, references);
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [family.Generator!()],
            parseOptions: GeneratorCompilation.ParseOptions,
            optionsProvider: new ConsumerOptionsProvider([], [])
        );
        driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        diagnostics.Should().BeEmpty($"only the last project of a section, not {assemblyName}, has the mistake");

        using var stream = new MemoryStream();
        var emitted = output.Emit(stream);
        emitted.Success.Should().BeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));

        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static string? _ProjectOf(CodeBlock? source) =>
        source is not null && _FileLine.Match(source.Code) is { Success: true } line
            ? line.Groups["project"].Value
            : null;

    [GeneratedRegex(
        @"^// (?<project>[\w.]+)/(?<file>[\w/]+\.cs)$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _FileLine { get; }

    [GeneratedRegex(
        @"\bclass\s+\w+[^{;]*:[^{;]*\bIModule\b",
        RegexOptions.CultureInvariant,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _ModuleDeclaration { get; }

    private static Compilation _CreateCompilation(
        Family family,
        string assemblyName,
        CodeBlock? source,
        ImmutableArray<MetadataReference> references
    )
    {
        var usings = _ImplicitUsings + string.Concat(family.Usings.Select(name => $"global using {name};\n"));

        // A catalog without a namespace generates into the project's root namespace, which the project's own code sees.
        if (family.SeesRootNamespace)
        {
            usings += "global using Consumer;\nnamespace Consumer { }\n";
        }

        List<(string Path, string Source)> sources = [("Usings.cs", usings)];
        var isProgram =
            source is not null
            && string.Equals(_FileLine.Match(source.Code).Groups["file"].Value, "Program.cs", StringComparison.Ordinal);

        if (source is not null)
        {
            sources.Add(("Snippet.cs", source.Code));

            if (family.HasModule && !_ModuleDeclaration.IsMatch(source.Code))
            {
                sources.Add(
                    (
                        "Module.cs",
                        $"namespace {assemblyName};\npublic sealed partial class AppModule : global::Headless.Hosting.IModule;"
                    )
                );
            }
        }

        return GeneratorCompilation
            .Create(assemblyName, sources, references)
            .WithOptions(
                new CSharpCompilationOptions(
                    isProgram ? OutputKind.ConsoleApplication : OutputKind.DynamicallyLinkedLibrary,
                    nullableContextOptions: NullableContextOptions.Enable
                )
            );
    }

    /// <summary>A <c>json</c> block names its file in a first-line comment, as the guides write it.</summary>
    private static ImmutableArray<AdditionalText> _Catalogs(IReadOnlyList<CodeBlock> blocks)
    {
        return
        [
            .. blocks
                .Where(block => string.Equals(block.Language, "json", StringComparison.Ordinal))
                .Select(block =>
                {
                    var newline = block.Code.IndexOf('\n', StringComparison.Ordinal);
                    var name = block.Code[..newline].TrimStart('/').Trim();

                    return (AdditionalText)new CatalogText(name, block.Code[(newline + 1)..]);
                }),
        ];
    }

    /// <summary>The <c>AdditionalFiles</c> metadata an <c>xml</c> block sets on a catalog file.</summary>
    private static Dictionary<string, Dictionary<string, string>> _ItemMetadata(IReadOnlyList<CodeBlock> blocks)
    {
        return blocks
            .Where(block => string.Equals(block.Language, "xml", StringComparison.Ordinal))
            .SelectMany(block => XElement.Parse(block.Code).Elements("AdditionalFiles"))
            .ToDictionary(
                item => item.Attribute("Include")!.Value,
                item =>
                    item.Attributes()
                        .Where(attribute =>
                            !string.Equals(attribute.Name.LocalName, "Include", StringComparison.Ordinal)
                        )
                        .ToDictionary(
                            attribute => $"build_metadata.AdditionalFiles.{attribute.Name.LocalName}",
                            attribute => attribute.Value,
                            StringComparer.Ordinal
                        ),
                StringComparer.Ordinal
            );
    }

    /// <summary>The build properties an <c>xml</c> block sets in the project file.</summary>
    private static Dictionary<string, string> _Properties(IReadOnlyList<CodeBlock> blocks)
    {
        return blocks
            .Where(block => string.Equals(block.Language, "xml", StringComparison.Ordinal))
            .Select(block => XElement.Parse(block.Code))
            .Where(root => string.Equals(root.Name.LocalName, "PropertyGroup", StringComparison.Ordinal))
            .Elements()
            .ToDictionary(
                property => $"build_property.{property.Name.LocalName}",
                property => property.Value,
                StringComparer.Ordinal
            );
    }

    private static Family _Family(string id)
    {
        return id switch
        {
            ['H', 'A', ..] or ['H', 'E', ..] => new(
                [
                    "FluentValidation",
                    "Headless.Api",
                    "Headless.Domain",
                    "Headless.Hosting",
                    "Headless.Mediator",
                    "Headless.Messaging",
                    "Headless.Primitives",
                    "Microsoft.AspNetCore.Builder",
                    "Microsoft.AspNetCore.Routing",
                    "Microsoft.Extensions.DependencyInjection",
                    "Microsoft.Extensions.Hosting",
                ],
                () => new AppModuleGenerator().AsSourceGenerator(),
                [
                    () => new RawResultEndpointAnalyzer(),
                    () => new DirectEndpointGroupMapAnalyzer(),
                    () => new MiddlewareOrderAnalyzer(),
                ],
                HasModule: true
            ),
            ['H', 'M', ..] => new(
                ["Headless.Messaging", "Headless.Reliability"],
                () => new AppModuleGenerator().AsSourceGenerator(),
                [],
                HasModule: true
            ),
            ['H', 'F', '0', ..] => new(
                ["Headless.Jobs", "Headless.Reliability"],
                () => new AppModuleGenerator().AsSourceGenerator(),
                [],
                HasModule: true
            ),
            ['H', 'F', '1', ..] => new(
                ["Headless.Primitives.Generator", "Headless.Primitives"],
                () => new PrimitiveGenerator().AsSourceGenerator(),
                []
            ),
            ['H', 'F', '2', ..] => new(
                [
                    "Headless.UnitOfWork",
                    "Headless.Messaging",
                    "Headless.Jobs",
                    "Headless.DistributedLocks",
                    "Headless.Fencing",
                    "Headless.Idempotency",
                    "Headless.Permissions",
                    "Headless.Settings",
                    "Headless.Features",
                    "Headless.Emails",
                    "Microsoft.EntityFrameworkCore",
                ],
                Generator: null,
                [
                    () => new AutonomousReceiverAnalyzer(),
                    () => new SendInsideBlockAnalyzer(),
                    () => new EnqueueAfterBlockAnalyzer(),
                    () => new TrackedContextAnalyzer(),
                ]
            ),
            ['H', 'F', '3', ..] => new(
                [
                    "Headless.Api",
                    "Headless.Caching",
                    "Headless.DistributedLocks",
                    "Headless.Emails",
                    "Headless.Permissions",
                    "Headless.Primitives",
                    "Headless.UnitOfWork",
                    "Microsoft.AspNetCore.Http",
                    "Microsoft.AspNetCore.Http.HttpResults",
                    "Microsoft.EntityFrameworkCore",
                ],
                () => new ResourceCatalogGenerator().AsSourceGenerator(),
                [
                    () => new IgnoredResultAnalyzer(),
                    () => new HiddenBlockFailureAnalyzer(),
                    () => new TypedKeyAnalyzer(),
                    () => new KeyDeclarationAnalyzer(),
                    () => new LoneValidationRuleAnalyzer(),
                    () => new ErrorCodeLiteralAnalyzer(),
                ],
                SeesRootNamespace: true
            ),
            ['H', 'R', 'E', 'S', 'X', ..] => new(
                ["Headless.Mediator", "Headless.Primitives", "FluentValidation"],
                () => new ResourceCatalogGenerator().AsSourceGenerator(),
                [() => new ErrorCodeLiteralAnalyzer(), () => new ValidationTextAnalyzer()],
                SeesRootNamespace: true
            ),
            _ => throw new InvalidOperationException($"Add the generator or analyzer that reports {id}."),
        };
    }

    private sealed record Family(
        string[] Usings,
        Func<ISourceGenerator>? Generator,
        Func<DiagnosticAnalyzer>[] Analyzers,
        bool SeesRootNamespace = false,
        bool HasModule = false
    );

    private sealed class CatalogText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) =>
            SourceText.From(text, Encoding.UTF8);
    }

    /// <summary>The build properties and item metadata a consumer project gives the generators.</summary>
    private sealed class ConsumerOptionsProvider(
        Dictionary<string, Dictionary<string, string>> metadata,
        Dictionary<string, string> properties
    ) : AnalyzerConfigOptionsProvider
    {
        private static readonly Options _Empty = new([with(StringComparer.Ordinal)]);

        private readonly Options _global = new(properties);

        public override AnalyzerConfigOptions GlobalOptions => _global;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => _Empty;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
            metadata.TryGetValue(textFile.Path, out var values) ? new Options(values) : _Empty;

        private sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) =>
                values.TryGetValue(key, out value);
        }
    }
}

internal sealed record BuildResult(ImmutableArray<Diagnostic> Diagnostics, ImmutableArray<Diagnostic> CompileErrors);
