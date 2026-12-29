// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Reflection.Emit;
using Headless.Reflection;
using Headless.Testing.Tests;

namespace Tests.Reflections;

public sealed class AssemblyHelperTests : TestBase
{
    public static class PublicNestedTarget
    {
        public static void Record(List<string> sink, int value) => sink.Add($"int:{value}");

        public static void Record(List<string> sink, string value) => sink.Add($"string:{value}");
    }

    public static class OpenGenericOuter<T>
    {
        public static class PublicNestedTarget
        {
#pragma warning disable CA1000 // Intentionally testing a static method on a type nested inside an open generic.
            public static void Record(List<string> sink, string value) => sink.Add($"open:{value}");
#pragma warning restore CA1000
        }
    }

    [Fact]
    public void should_load_assemblies_from_a_relative_folder_path()
    {
        // given - build a relative path from the current working directory to a temporary folder holding one assembly
        var tempDir = Path.Combine(Path.GetTempPath(), $"headless-asm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            var sourceAssembly = typeof(AssemblyHelper).Assembly.Location;
            var targetAssembly = Path.Combine(tempDir, Path.GetFileName(sourceAssembly));
            File.Copy(sourceAssembly, targetAssembly);

            var relativeFolder = Path.GetRelativePath(Directory.GetCurrentDirectory(), tempDir);
            Path.IsPathFullyQualified(relativeFolder).Should().BeFalse();

            // when
            var loaded = AssemblyHelper.LoadAssemblies(relativeFolder, SearchOption.TopDirectoryOnly);

            // then
            loaded.Should().ContainSingle();
            loaded[0].GetName().Name.Should().Be(typeof(AssemblyHelper).Assembly.GetName().Name);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void should_invoke_overloaded_static_methods_on_public_nested_types_and_skip_dynamic_assemblies()
    {
        // given
        var sink = new List<string>();
        var dynamicAssembly = AssemblyBuilder.DefineDynamicAssembly(
            new AssemblyName("Headless.DynamicTestAssembly"),
            AssemblyBuilderAccess.Run
        );
        Assembly[] assemblies = [dynamicAssembly, typeof(AssemblyHelperTests).Assembly];

        // when
        assemblies.InvokeAllStaticMethods(nameof(PublicNestedTarget), nameof(PublicNestedTarget.Record), sink, "hello");
        assemblies.InvokeAllStaticMethods(nameof(PublicNestedTarget), nameof(PublicNestedTarget.Record), sink, 42);

        // then
        sink.Should().Equal("string:hello", "int:42");
    }

    [Fact]
    public void should_tolerate_partial_type_load_failures_when_invoking_static_methods()
    {
        // given
        var sink = new List<string>();
        var partialAssembly = new PartiallyLoadableAssembly(typeof(PublicNestedTarget));

        // when
        partialAssembly.InvokeAllStaticMethods(nameof(PublicNestedTarget), nameof(PublicNestedTarget.Record), sink, 7);

        // then
        sink.Should().Equal("int:7");
    }

    private sealed class PartiallyLoadableAssembly(Type loadableType) : Assembly
    {
        public override Type[] GetExportedTypes() => throw new FileNotFoundException("Simulated missing dependency.");

        public override Type[] GetTypes() =>
            throw new ReflectionTypeLoadException([loadableType, null], [null, new FileNotFoundException("Missing.")]);
    }
}
