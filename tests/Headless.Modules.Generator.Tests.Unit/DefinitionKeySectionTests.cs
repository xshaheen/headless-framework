// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Proves which declared keys the module hands to the start, and under which member and name.</summary>
public sealed class DefinitionKeySectionTests : TestBase
{
    private const string _Section = "AppModule.DefinitionKeys.g.cs";

    private const string _Usings = """
        using System.Collections.Generic;
        using Headless.Features;
        using Headless.Permissions;
        using Headless.Settings;

        """;

    [Fact]
    public void should_pass_every_key_with_its_name_and_member_by_family()
    {
        var source = _SectionOf(
            """
            namespace Shop;
            public static class Keys
            {
                public static readonly Feature<bool> Export = new("Reports.Export");
                public static readonly Setting<int> PageSize = new("Orders.PageSize", SettingScope.Tenant);
                public static readonly Permission Edit = new("Orders.Edit");
                public static readonly Permission Close = new("Orders.Close");
            }
            """
        );

        _KeysIn(source)
            .Should()
            .Equal(
                "global::Headless.Permissions.Permission",
                "\"Orders.Close\", \"Shop.Keys.Close\"",
                "\"Orders.Edit\", \"Shop.Keys.Edit\"",
                "global::Headless.Settings.Setting",
                "\"Orders.PageSize\", \"Shop.Keys.PageSize\"",
                "global::Headless.Features.Feature",
                "\"Reports.Export\", \"Shop.Keys.Export\""
            );
    }

    [Theory]
    [InlineData("""public static readonly Permission Edit = new("Orders.Edit");""")]
    [InlineData("""public static readonly Permission Edit = new Permission("Orders.Edit");""")]
    [InlineData("""private static readonly Permission Edit = new(name: "Orders.Edit");""")]
    [InlineData("""static readonly Permission? Edit = (new Permission("Orders.Edit"))!;""")]
    [InlineData("""public static readonly Permission Edit; static Keys() { Edit = new("Orders.Edit"); }""")]
    [InlineData("""const string Name = "Orders" + ".Edit"; public static readonly Permission Edit = new(Name);""")]
    [InlineData("""public static Permission Edit { get; } = new("Orders.Edit");""")]
    [InlineData("""public static Permission Edit => new("Orders.Edit");""")]
    public void should_find_a_key_in_every_static_declaration(string member)
    {
        _KeysIn(_SectionOf($$"""namespace Shop; public sealed class Keys { {{member}} }"""))
            .Should()
            .Equal("global::Headless.Permissions.Permission", "\"Orders.Edit\", \"Shop.Keys.Edit\"");
    }

    [Fact]
    public void should_name_the_whole_path_of_a_key_in_a_nested_class()
    {
        const string source = """
            namespace Shop;
            public static class Keys
            {
                public static class Orders { public static readonly Permission Read = new("Orders.Read"); }
                private static class Refunds { public static readonly Permission Read = new("Refunds.Read"); }
            }
            """;

        _KeysIn(_SectionOf(source))
            .Should()
            .Equal(
                "global::Headless.Permissions.Permission",
                "\"Orders.Read\", \"Shop.Keys.Orders.Read\"",
                "\"Refunds.Read\", \"Shop.Keys.Refunds.Read\""
            );
    }

    [Fact]
    public void should_read_the_name_of_a_setting_wherever_its_argument_stands()
    {
        _KeysIn(
                _SectionOf(
                    """
                    public static class Keys
                    {
                        public static readonly Setting Size = new Setting<int>(scope: SettingScope.Tenant, name: "Page.Size");
                    }
                    """
                )
            )
            .Should()
            .Equal("global::Headless.Settings.Setting", "\"Page.Size\", \"Keys.Size\"");
    }

    [Theory]
    [InlineData("""public static readonly Permission Edit = Permission.FromRuntimeName("Orders.Edit");""")]
    [InlineData("""public static Permission Of(string name) => new(name);""")]
    [InlineData("""public static Permission Of() { return new Permission("Orders.Edit"); }""")]
    [InlineData("""public static readonly Permission Edit = new(System.Environment.MachineName);""")]
    [InlineData("""public static readonly Permission Edit = new(" ");""")]
    [InlineData("""public static readonly string Edit = new('a', 3);""")]
    [InlineData("""public static readonly Other.Permission Edit = new("Orders.Edit");""")]
    [InlineData("""static Keys() { _ = new Other.Holder { Edit = new("Orders.Edit") }; }""")]
    [InlineData("""static Keys() { var holder = new Other.Holder(); holder.Edit = new("Orders.Edit"); }""")]
    [InlineData("""static Keys() { Other.Holder.Shared = new("Orders.Edit"); }""")]
    [InlineData("""static Permission? Edit; static Keys() { System.Action set = () => Edit = new("Orders.Edit"); }""")]
    [InlineData(
        """static Permission? Edit; static Keys() { Set(); static void Set() { Edit = new("Orders.Edit"); } }"""
    )]
    public void should_leave_out_what_declares_no_key_with_a_constant_name(string member)
    {
        var driver = _Run(
            $$"""
            public static class Keys { {{member}} }
            namespace Other
            {
                public sealed class Permission(string name) { public string Name => name; }
                public sealed class Holder
                {
                    public static Headless.Permissions.Permission? Shared;
                    public Headless.Permissions.Permission? Edit { get; set; }
                }
            }
            """
        );

        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    [Fact]
    public void should_give_a_project_that_declares_only_keys_a_module_that_says_which_packages_read_it()
    {
        var driver = _Run(
            """
            public static class Keys
            {
                public static readonly Permission Edit = new("Orders.Edit");
                public static readonly Feature<bool> Export = new("Reports.Export");
            }
            """
        );

        GeneratorTestHelper
            .HintNames(driver)
            .Should()
            .BeEquivalentTo(_Section, "AppModule.g.cs", "AppModule.Facts.g.cs");
        GeneratorTestHelper
            .Source(driver, "AppModule.Facts.g.cs")
            .Should()
            .Contain(
                """ModuleFact("module-used-by", typeof(global::Orders.Api.AppModule), Identity = "Headless.Permissions")"""
            )
            .And.Contain(
                """ModuleFact("module-used-by", typeof(global::Orders.Api.AppModule), Identity = "Headless.Features")"""
            )
            .And.NotContain("Identity = \"Headless.Settings\"");
    }

    [Theory]
    [InlineData(
        "Headless.Permissions",
        "public static readonly Permission Edit = new(\"Orders.Edit\");",
        "the start does not check the permissions that project 'Shop.Contracts' declares"
    )]
    [InlineData(
        "Headless.Settings",
        "public static readonly Setting<int> Size = new(\"Page.Size\", SettingScope.Tenant);",
        "the start does not check the settings that project 'Shop.Contracts' declares"
    )]
    [InlineData(
        "Headless.Features",
        "public static readonly Feature<bool> Export = new(\"Reports.Export\");",
        "the start does not check the features that project 'Shop.Contracts' declares"
    )]
    public void should_ask_for_a_module_of_keys_only_in_a_host_that_can_set_the_family_up(
        string package,
        string key,
        string expected
    )
    {
        var contracts = HostTestProjects.Library(
            "Shop.Contracts",
            $$"""{{_Usings}} namespace Shop.Contracts; public static class Keys { {{key}} }"""
        );
        var tools = HostTestProjects.Library(
            "Shop.Tools",
            "namespace Shop.Tools; public sealed record Clean : IRequest;" + HostTestProjects.Handler("Clean")
        );
        var family = HostTestProjects.Library(package, "public static class Setup;", module: "");
        const string host = "new ServiceCollection().AddModule<Shop.Tools.AppModule>();";

        HostTestProjects.Host(host, [tools, contracts]).Should().BeEmpty();
        HostTestProjects
            .Host(host, [tools, contracts, family])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith($"HA021: Nobody adds the module 'Shop.Contracts.AppModule', so {expected}");

        // A host that shares the project with another application leaves the module out, and nothing else is reported.
        const string exemption =
            "[assembly: HostCheckExemption(\"HA021\", typeof(Shop.Contracts.AppModule), \"Another host defines them.\")]\n";
        HostTestProjects.Host(exemption + host, [tools, contracts, family]).Should().BeEmpty();
    }

    private static string _SectionOf(string source) => GeneratorTestHelper.Source(_Run(source), _Section);

    private static GeneratorDriver _Run(string source)
    {
        var driver = GeneratorTestHelper.Run(_Usings + source, out var diagnostics);
        diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).Should().BeEmpty();

        return driver;
    }

    /// <summary>The key type of each call, and the arguments of each key after it.</summary>
    private static IEnumerable<string> _KeysIn(string source)
    {
        foreach (var line in source.Split('\n').Select(line => line.Trim()))
        {
            if (line.StartsWith("global::Headless.Hosting.ModuleServices.AddKeys<", StringComparison.Ordinal))
            {
                yield return line.Split('<', '>')[1];
            }
            else if (line.Contains("DeclaredKey(", StringComparison.Ordinal))
            {
                yield return line.Split("DeclaredKey(")[1].TrimEnd(')');
            }
        }
    }
}
