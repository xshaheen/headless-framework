// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel.DataAnnotations;
using Headless.Generator.Primitives;
using Headless.Generator.Primitives.Models;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Tests.Helpers;

internal static class TestHelpers
{
    // Cache assembly references to avoid repeated enumeration across tests
    internal static Lazy<ImmutableArray<MetadataReference>> References { get; } =
        new(() =>
            GeneratorCompilation.LoadedAssemblyReferences(
                typeof(PrimitiveGenerator).Assembly,
                typeof(IPrimitive<>).Assembly,
                typeof(DisplayAttribute).Assembly
            )
        );

    internal static GeneratedOutput GetGeneratedOutput<T>(string source, PrimitiveGlobalOptions? globalOptions = null)
        where T : IIncrementalGenerator, new()
    {
        var compilation = GeneratorCompilation.Create("generator_Test", [(string.Empty, source)], References.Value);

        var originalTreeCount = compilation.SyntaxTrees.Length;
        var generator = new T();

        var driver = CSharpGeneratorDriver
            .Create(generator)
            .WithUpdatedParseOptions(GeneratorCompilation.ParseOptions)
            .WithUpdatedAnalyzerConfigOptions(
                new PrimitiveConfigOptionsProvider(globalOptions ?? new PrimitiveGlobalOptions())
            );

        var newDriver = driver.RunGeneratorsAndUpdateCompilation(
            compilation,
            out var outputCompilation,
            out var diagnostics
        );
        var trees = outputCompilation.SyntaxTrees.ToList();

        return new(
            diagnostics,
            trees.Count != originalTreeCount ? trees[1..].ConvertAll(x => x.ToString()) : [],
            newDriver
        );
    }

    /// <summary>Sets only <c>PrimitiveJsonConverters</c>, and leaves it unset when the value is null.</summary>
    internal sealed class JsonPropertyOptionsProvider(string? value) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            throw new NotSupportedException("Source generators do not need this");
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            throw new NotSupportedException("Source generators do not need this");
        }

        public override AnalyzerConfigOptions GlobalOptions { get; } = new JsonPropertyOptions(value);

        private sealed class JsonPropertyOptions(string? json) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
            {
                value = key is "build_property.PrimitiveJsonConverters" ? json : null;
                return value is not null;
            }
        }
    }

    internal sealed class PrimitiveConfigOptionsProvider(PrimitiveGlobalOptions options) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            throw new NotSupportedException("Source generators do not need this");
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            throw new NotSupportedException("Source generators do not need this");
        }

        public override AnalyzerConfigOptions GlobalOptions { get; } = new DomainPrimitivesOptions(options);

        private sealed class DomainPrimitivesOptions(PrimitiveGlobalOptions options) : AnalyzerConfigOptions
        {
            public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value)
            {
                switch (key)
                {
                    case "build_property.PrimitiveJsonConverters":
                        value = options.GenerateJsonConverters.ToString();
                        return true;
                    case "build_property.PrimitiveTypeConverters":
                        value = options.GenerateTypeConverters.ToString();
                        return true;
                    case "build_property.PrimitiveXmlConverters":
                        value = options.GenerateXmlConverters.ToString();
                        return true;
                    case "build_property.PrimitiveEntityFrameworkValueConverters":
                        value = options.GenerateEntityFrameworkValueConverters.ToString();
                        return true;
                    case "build_property.PrimitiveDapperConverters":
                        value = options.GenerateDapperConverters.ToString();
                        return true;
                    case "build_property.PrimitiveMessagePackFormatters":
                        value = options.GenerateMessagePackFormatters.ToString();
                        return true;
                    default:
                        value = null;
                        return false;
                }
            }
        }
    }
}
