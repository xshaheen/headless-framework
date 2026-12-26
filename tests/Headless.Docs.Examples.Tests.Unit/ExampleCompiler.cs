// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using Headless.Checks;
using Headless.Jobs.SourceGenerator;
using Headless.Messaging.SourceGenerator;
using Headless.Modules.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Tests;

/// <summary>
/// Compiles one guide example on its own, against the guide's prelude, with the Messaging, Jobs, and module source
/// generators running, and returns the diagnostics that make it wrong.
/// </summary>
/// <remarks>
/// An example may mix using directives, assembly attributes, type declarations, loose class members, and statements
/// in any order, the way a reader sees them. The compiler keeps directives and types at file level, moves loose
/// members into a class that derives from the prelude's <c>Ambient</c> class, and moves statements into an async
/// method of that class, so the prelude's ambient names (<c>builder</c>, <c>services</c>, ...) resolve and repeated
/// type names in different examples never collide. <c>#line</c> directives map every diagnostic back to the guide's
/// line.
/// </remarks>
public static partial class ExampleCompiler
{
    private const string _DefaultAssemblyName = "MyApp";

    private static readonly CSharpParseOptions _ParseOptions = CSharpParseOptions.Default.WithLanguageVersion(
        LanguageVersion.Latest
    );

    private static readonly CSharpParseOptions _ExampleParseOptions = _ParseOptions.WithKind(SourceCodeKind.Script);

    // Every assembly the test host resolves: the framework packages the examples call and the shared frameworks.
    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(file =>
                    !string.Equals(
                        Path.GetFileName(file),
                        Path.GetFileName(typeof(ExampleCompiler).Assembly.Location),
                        StringComparison.Ordinal
                    )
                )
                .Select(file => (MetadataReference)MetadataReference.CreateFromFile(file)),
        ]
    );

    /// <summary>
    /// Compiles <paramref name="example"/> with the <paramref name="preludes"/> of its guide and returns each failure
    /// as <c>file:line: id: message</c>; an empty list means the example compiles.
    /// </summary>
    /// <remarks>
    /// A failure is a compiler error, use of an obsolete member, or any source generator warning or error. Other
    /// warnings pass: an example is a fragment, so unused locals and similar findings say nothing about its accuracy.
    /// </remarks>
    public static IReadOnlyList<string> Compile(
        DocExample example,
        IEnumerable<(string Path, string Source)> preludes,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(example);
        Argument.IsNotNull(preludes);

        var (code, usingKeywords) = _StripUsingKeywords(example);

        // The #line directive makes every location in the example's own tree, and every node copied from it, report
        // the guide's file and line.
        var exampleTree = CSharpSyntaxTree.ParseText(
            $"#line {example.Line + 1} \"{example.Document}\"\n{code}",
            _ExampleParseOptions,
            "Example.csx",
            Encoding.UTF8,
            cancellationToken
        );

        // Translation copies nodes without the tokens a parser skipped, so a syntax error must fail on its own.
        var syntaxErrors = exampleTree
            .GetDiagnostics(cancellationToken)
            .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error)
            .Select(_Format)
            .ToList();

        if (syntaxErrors.Count > 0)
        {
            return syntaxErrors;
        }

        var modules = _ModuleReferences(example.Code);
        var assemblyName = modules.Count > 0 ? modules[0].Namespace : _DefaultAssemblyName;

        var trees = preludes
            .Select(prelude =>
                CSharpSyntaxTree.ParseText(
                    prelude.Source,
                    _ParseOptions,
                    prelude.Path,
                    Encoding.UTF8,
                    cancellationToken
                )
            )
            .Append(
                CSharpSyntaxTree.ParseText(
                    _Translate((CompilationUnitSyntax)exampleTree.GetRoot(cancellationToken), usingKeywords),
                    _ParseOptions,
                    "Example.cs",
                    Encoding.UTF8,
                    cancellationToken
                )
            );

        var compilation = CSharpCompilation.Create(
            assemblyName,
            trees,
            _References.Value,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );

        CSharpGeneratorDriver
            .Create(
                [
                    new MessagingIncrementalSourceGenerator().AsSourceGenerator(),
                    new JobsIncrementalSourceGenerator().AsSourceGenerator(),
                    new AppModuleGenerator().AsSourceGenerator(),
                ],
                parseOptions: _ParseOptions,
                optionsProvider: new BuildOptionsProvider()
            )
            .RunGeneratorsAndUpdateCompilation(
                compilation,
                out var generated,
                out var generatorDiagnostics,
                cancellationToken
            );

        // A module from an assembly the example does not show (its own consumers live elsewhere) is stubbed, so the
        // example can still name it in AddModule<T>(). When the example's own types made the generators emit source,
        // the first module names that assembly and must be the generated one: it is never stubbed, so a module the
        // generator stopped emitting, or renamed, fails below instead of compiling against a stand-in.
        var generatorEmitted = generated.SyntaxTrees.Skip(compilation.SyntaxTrees.Length).Any();
        var stubs = modules
            .Skip(generatorEmitted ? 1 : 0)
            .Where(module => generated.GetTypeByMetadataName(module.FullName) is null)
            .Select(module =>
                CSharpSyntaxTree.ParseText(
                    _Stub(module),
                    _ParseOptions,
                    $"{module.FullName}.Stub.cs",
                    Encoding.UTF8,
                    cancellationToken
                )
            );
        generated = generated.AddSyntaxTrees(stubs);

        return
        [
            .. generatorDiagnostics
                .Where(diagnostic => diagnostic.Severity >= DiagnosticSeverity.Warning)
                .Concat(
                    generated
                        .GetDiagnostics(cancellationToken)
                        .Where(diagnostic => diagnostic.Severity is DiagnosticSeverity.Error || _IsObsolete(diagnostic))
                )
                .Select(_Format),
        ];
    }

    // Script syntax, the only kind that takes statements and class members in any order, rejects a top-level `using`
    // declaration, which a Program.cs accepts. The parser therefore sees those declarations without their keywords,
    // and the translation writes them back, so the compiler still checks that each value can be disposed.
    private static (string Code, Dictionary<int, string> Keywords) _StripUsingKeywords(DocExample example)
    {
        var lines = example.Code.Split('\n');
        var stripped = new Dictionary<int, string>();

        for (var index = 0; index < lines.Length; index++)
        {
            var match = _UsingDeclaration.Match(lines[index]);

            if (match.Success)
            {
                lines[index] = lines[index][match.Length..];
                stripped.Add(example.Line + 1 + index, match.Value);
            }
        }

        return (string.Join('\n', lines), stripped);
    }

    private static string _RestoreUsingKeywords(string code, LinePosition start, Dictionary<int, string> keywords)
    {
        var lines = code.Split('\n');

        // A node that starts mid-line follows the declaration on that line, which already takes the keywords.
        for (var index = start.Character == 0 ? 0 : 1; index < lines.Length; index++)
        {
            lines[index] = keywords.GetValueOrDefault(start.Line + 1 + index) + lines[index];
        }

        return string.Join('\n', lines);
    }

    private static bool _IsObsolete(Diagnostic diagnostic) => diagnostic.Id is "CS0612" or "CS0618";

    private static string _Format(Diagnostic diagnostic)
    {
        var span = diagnostic.Location.GetMappedLineSpan();
        var where = span.IsValid ? $"{span.Path}:{span.StartLinePosition.Line + 1}" : "(no location)";

        return $"{where}: {diagnostic.Id}: {diagnostic.GetMessage(System.Globalization.CultureInfo.InvariantCulture)}";
    }

    private static string _Translate(CompilationUnitSyntax root, Dictionary<int, string> usingKeywords)
    {
        var fileLevel = new StringBuilder();
        var members = new StringBuilder();
        var statements = new StringBuilder();

        foreach (var node in root.Externs.Cast<SyntaxNode>().Concat(root.Usings).Concat(root.AttributeLists))
        {
            _Append(fileLevel, node, usingKeywords);
        }

        foreach (var member in root.Members)
        {
            var target = member switch
            {
                GlobalStatementSyntax => statements,
                // A script parses a top-level `var x = ...;` as a field; without modifiers it is a local variable.
                FieldDeclarationSyntax { Modifiers.Count: 0 } => statements,
                BaseTypeDeclarationSyntax or DelegateDeclarationSyntax or BaseNamespaceDeclarationSyntax => fileLevel,
                _ => members,
            };

            _Append(target, member, usingKeywords);
        }

        return $$"""
            {{fileLevel}}
            internal sealed class Example : DocsPrelude.Ambient
            {
            {{members}}
                private async global::System.Threading.Tasks.Task RunAsync()
                {
            {{statements}}
                    await global::System.Threading.Tasks.Task.CompletedTask;
                }
            }
            """;
    }

    private static void _Append(StringBuilder builder, SyntaxNode node, Dictionary<int, string> usingKeywords)
    {
        var mapped = node.GetLocation().GetMappedLineSpan();

        builder
            .Append("#line ")
            .Append(mapped.StartLinePosition.Line + 1)
            .Append(" \"")
            .Append(mapped.Path)
            .AppendLine("\"")
            .AppendLine(_RestoreUsingKeywords(node.ToString(), mapped.StartLinePosition, usingKeywords))
            .AppendLine("#line default");
    }

    private static List<(string Namespace, string FullName, string Kind)> _ModuleReferences(string code)
    {
        return
        [
            .. _ModuleReference
                .Matches(code)
                .Select(match => (match.Groups["ns"].Value, match.Value, match.Groups["kind"].Value))
                .Distinct(),
        ];
    }

    private static string _Stub((string Namespace, string FullName, string Kind) module)
    {
        var (contract, parameter) = module.Kind switch
        {
            "MessagingModule" => (
                "global::Headless.Messaging.IMessagingModule",
                "global::Headless.Messaging.MessagingCatalogBuilder catalog"
            ),
            "JobsModule" => ("global::Headless.Jobs.IJobsModule", "global::Headless.Jobs.JobsCatalogBuilder catalog"),
            _ => (
                "global::Headless.Hosting.IModule",
                "global::Microsoft.Extensions.DependencyInjection.IServiceCollection services"
            ),
        };

        return $$"""
            namespace {{module.Namespace}}
            {
                public sealed class {{module.Kind}} : {{contract}}
                {
                    static void {{contract}}.Register({{parameter}}) { }
                }
            }
            """;
    }

    // The keywords of a declaration at the block's own indentation: a type, a name, and `=` follow. A directive, an
    // alias (one name before `=`), and the `using (...)` statement do not match.
    [GeneratedRegex(
        @"^(await )?using (?=(?!static |unsafe )[\w.]+(<[^=;()]*>)?\??(\[\])? \w+ *=)",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _UsingDeclaration { get; }

    [GeneratedRegex(
        @"\b(?<ns>[A-Za-z_][\w.]*)\.(?<kind>MessagingModule|JobsModule|AppModule)\b",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _ModuleReference { get; }

    // What the build of an application hands the generators: the package turns the module of the project on.
    private sealed class BuildOptionsProvider : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new BuildOptions();

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    private sealed class BuildOptions : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
        {
            value = string.Equals(key, "build_property.GenerateHeadlessAppModule", StringComparison.Ordinal)
                ? "true"
                : null;

            return value is not null;
        }
    }
}
