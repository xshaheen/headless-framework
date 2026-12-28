// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class DefinitionProviderSectionTests : TestBase
{
    [Theory]
    [InlineData("Permission", "Permissions")]
    [InlineData("Setting", "Settings")]
    [InlineData("Feature", "Features")]
    public void should_register_the_providers_of_every_family_in_name_order(string family, string package)
    {
        var driver = _Run(
            family,
            package,
            """
            internal sealed class B : @I { @Define }
            public sealed class A(System.TimeProvider clock) : @I { @Define }
            public abstract class Base : @I { @Define }
            public class Base<T> : @I { @Define }
            public sealed class C : Base<int>;
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        GeneratorTestHelper
            .Source(driver, "AppModule.DefinitionProviders.g.cs")
            .Split('\n')
            .Where(line => line.Contains("DefinitionProvider<", StringComparison.Ordinal))
            .Select(line => line.Trim())
            .Should()
            .Equal(
                new[] { "A", "B", "C" }.Select(name =>
                    $"global::Headless.{package}.Setup{family}Definitions.Add{family}DefinitionProvider<global::Shop.{name}>(services);"
                )
            );
        GeneratorTestHelper.Facts(driver, family.ToLowerInvariant() + "-definition-provider").Should().HaveCount(3);
    }

    [Theory]
    [InlineData(
        "public static class Feature { private sealed class P : @I { @Define } }",
        "generated code cannot name 'Shop.Feature.P'"
    )]
    [InlineData(
        "public sealed class P(string prefix) : @I { @Define }",
        "its constructor takes 'string', which is a value and not a service"
    )]
    [InlineData("public sealed class P<T> : @I { @Define }", "generated code has no type arguments for it")]
    [InlineData("public struct P : @I { @Define }", "it is a struct")]
    public void should_report_a_provider_that_it_cannot_register(string declaration, string reason)
    {
        var driver = _Run("Permission", "Permissions", declaration, out _);

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA019 P:")
            .And.Contain("the application does not get the permissions it defines: " + reason)
            .And.Contain("services.AddSingleton<IPermissionDefinitionProvider>(provider => new P");
    }

    [Fact]
    public void should_report_a_class_of_two_families_once()
    {
        var driver = _Run(
            "Permission",
            "Permissions",
            "public sealed class P(string prefix) : @I, Headless.Settings.ISettingDefinitionProvider { @Define public void Define(Headless.Settings.ISettingDefinitionContext context) { } }",
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA019 P:");
    }

    [Fact]
    public void should_not_report_a_provider_that_is_registered_by_hand()
    {
        var driver = _Run(
            "Permission",
            "Permissions",
            """
            public sealed class P(string prefix) : @I { @Define }
            public static class Setup
            {
                public static void Add(IServiceCollection services) => services.AddSingleton<@I>(new P("a"));
            }
            """,
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData("services.AddSingleton<@I>(new P(\"a\"));", false)]
    [InlineData("services.AddSingleton<@I>(_ => new P(\"a\"));", false)]
    [InlineData("services.AddSingleton(new P(\"a\"));", true)]
    [InlineData("services.AddSingleton<@I, P>();", true)]
    public void should_leave_out_only_a_provider_that_the_project_makes_for_the_contract(
        string registration,
        bool isRegistered
    )
    {
        var driver = _Run(
            "Setting",
            "Settings",
            "public sealed class P(string prefix = \"\") : @I { @Define }"
                + " public static class Setup { public static void Add(IServiceCollection services) { "
                + registration
                + " } }",
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        GeneratorTestHelper
            .HintNames(driver)
            .Contains("AppModule.DefinitionProviders.g.cs", StringComparer.Ordinal)
            .Should()
            .Be(isRegistered);
    }

    [Fact]
    public void should_not_report_a_provider_that_is_only_the_base_of_another()
    {
        var driver = _Run(
            "Feature",
            "Features",
            "public class Base : @I { protected Base() { } @Define } public sealed class P : Base;",
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        GeneratorTestHelper.Facts(driver, "feature-definition-provider").Should().ContainSingle();
    }

    private static GeneratorDriver _Run(
        string family,
        string package,
        string declaration,
        out ImmutableArray<Diagnostic> compilation
    ) =>
        GeneratorTestHelper.Run(
            $"""
            using Headless.{package};
            using Microsoft.Extensions.DependencyInjection;

            namespace Shop;

            {declaration
                .Replace("@I", $"I{family}DefinitionProvider", StringComparison.Ordinal)
                .Replace("@Define", $"public void Define(I{family}DefinitionContext context) {{ }}", StringComparison.Ordinal)}
            """,
            out compilation
        );
}
