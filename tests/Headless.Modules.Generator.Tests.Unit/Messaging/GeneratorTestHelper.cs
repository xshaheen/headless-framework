// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Modules.Generator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Messaging;

internal static class GeneratorTestHelper
{
    public const string AssemblyName = "Messaging.SourceGenerator.Tests";

    private static readonly Lazy<ImmutableArray<MetadataReference>> _References = new(() =>
        GeneratorCompilation.LoadedAssemblyReferences(
            typeof(IModule).Assembly,
            typeof(BusConsumerAttribute).Assembly,
            typeof(IRequestClient).Assembly, // Messaging.Queue.Abstractions, which request samples call
            // The catalog's consumer methods take a failure policy factory, so generated modules compile against it.
            typeof(Headless.Reliability.FailurePolicy).Assembly,
            typeof(ActivatorUtilities).Assembly,
            typeof(GeneratorTestHelper).Assembly
        )
    );

    /// <summary>
    /// The assemblies a project gets when it references only <c>Headless.Messaging.Abstractions</c>: that assembly, what
    /// it references, and the shared framework.
    /// </summary>
    public static ImmutableArray<MetadataReference> ContractsOnlyReferences()
    {
        var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        var pending = new Queue<Assembly>([typeof(BusConsumerAttribute).Assembly]);
        var contracts = new HashSet<string>(StringComparer.Ordinal);

        while (pending.TryDequeue(out var assembly))
        {
            if (
                string.Equals(Path.GetDirectoryName(assembly.Location), runtime, StringComparison.Ordinal)
                || !contracts.Add(assembly.Location)
            )
            {
                continue;
            }

            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                pending.Enqueue(Assembly.Load(reference));
            }
        }

        // The runtime folder also holds native libraries, which are no references; the host's own list names only the
        // managed ones.
        return
        [
            .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
                .Split(Path.PathSeparator)
                .Where(path => string.Equals(Path.GetDirectoryName(path), runtime, StringComparison.Ordinal))
                .Concat(contracts)
                .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ];
    }

    public static GeneratorDriver Run(string source) => Run(source, out _);

    public static GeneratorDriver Run(string source, out ImmutableArray<Diagnostic> compilationDiagnostics) =>
        Run(source, out compilationDiagnostics, out _);

    public static GeneratorDriver Run(
        string source,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        out Compilation outputCompilation
    ) => Run(AssemblyName, source, [], out compilationDiagnostics, out outputCompilation);

    /// <summary>
    /// Runs the generator over one source file in an assembly named <paramref name="assemblyName"/> that also references
    /// <paramref name="additionalReferences"/>, such as another generated assembly.
    /// </summary>
    public static GeneratorDriver Run(
        string assemblyName,
        string source,
        IReadOnlyCollection<MetadataReference> additionalReferences,
        out ImmutableArray<Diagnostic> compilationDiagnostics,
        out Compilation outputCompilation,
        bool declareModule = true
    )
    {
        var compilation = GeneratorCompilation.Create(
            assemblyName,
            [(assemblyName + ".cs", source)],
            _References.Value.AddRange(additionalReferences)
        );
        if (declareModule)
        {
            compilation = Tests.GeneratorTestHelper.DeclareModule(compilation);
        }

        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new AppModuleGenerator().AsSourceGenerator()],
            parseOptions: GeneratorCompilation.ParseOptions,
            optionsProvider: Tests.GeneratorTestHelper.Options()
        );
        var result = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out outputCompilation,
            out var generatorDiagnostics
        );
        compilationDiagnostics = outputCompilation.GetDiagnostics().AddRange(generatorDiagnostics);
        return result;
    }

    /// <summary>The messaging part of the generated module.</summary>
    public static string Source(GeneratorDriver driver) =>
        Tests.GeneratorTestHelper.Source(driver, "AppModule.Messaging.g.cs");

    /// <summary>The calls that register a consumer, one per consumed message.</summary>
    public static string[] RegistrationLines(string source) =>
        [
            .. source
                .Split('\n')
                .Select(line => line.Trim())
                .Where(line => line.StartsWith("catalog.Add", StringComparison.Ordinal)),
        ];

    /// <summary>Diagnostics the generator itself reported.</summary>
    public static IEnumerable<Diagnostic> GeneratorDiagnostics(GeneratorDriver driver) =>
        driver.GetRunResult().Diagnostics;

    /// <summary>A library compilation that references the Messaging runtime and this test assembly.</summary>
    public static CSharpCompilation CreateCompilation(
        string assemblyName,
        IReadOnlyCollection<(string Path, string Source)> sources,
        string module = "public"
    ) =>
        Tests.GeneratorTestHelper.DeclareModule(
            GeneratorCompilation.Create(assemblyName, sources, _References.Value),
            module
        );
}
