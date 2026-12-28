// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator;
using Headless.Modules.SourceGenerator.Host;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Proves a module that only a package reads is asked for only in a host that references the package.</summary>
public sealed class ModuleUseTests : TestBase
{
    private const string _Plugin = """
        namespace Shop { public interface IPlugin<T>; }
        namespace Shop.Orders { public sealed class Printer : Shop.IPlugin<int>; }
        """;

    private static readonly MetadataReference _Tools = HostTestProjects.Library(
        "Shop.Tools",
        "namespace Shop.Tools; public sealed record Clean : IRequest;" + HostTestProjects.Handler("Clean")
    );

    private static readonly MetadataReference _Permissions = _Package("Headless.Permissions");
    private static readonly MetadataReference _Features = _Package("Headless.Features");

    private static readonly AppModuleGenerator _UsedByTwo = _Generator("Headless.Permissions", "Headless.Settings");

    [Fact]
    public void should_not_ask_for_the_module_in_a_host_that_references_no_package_that_reads_it()
    {
        HostTestProjects.Host(_HostSource(), [_Tools, _Orders(_UsedByTwo), _Features]).Should().BeEmpty();
    }

    [Fact]
    public void should_ask_for_the_module_and_say_what_is_lost_when_the_host_references_one_package_that_reads_it()
    {
        HostTestProjects
            .Host(_HostSource(), [_Tools, _Orders(_UsedByTwo), _Permissions, _Features])
            .Should()
            .Equal(
                "HA021: Nobody adds the module 'Shop.Orders.AppModule', so the start does not check the permissions that project 'Shop.Orders' declares, and a misspelled or undefined one denies access silently: add it where the host registers its services, with services.AddModule<Shop.Orders.AppModule>(); if the host leaves it out on purpose, add [assembly: Headless.Hosting.HostCheckExemption(\"HA021\", typeof(Shop.Orders.AppModule), \"why this is deliberate\")]"
            );
    }

    [Fact]
    public void should_ask_for_a_module_with_any_other_part_in_every_host()
    {
        var orders = _Orders(
            _UsedByTwo,
            "public sealed record Close : IRequest;" + HostTestProjects.Handler("Close", "CloseHandler")
        );

        HostTestProjects
            .Host(_HostSource(), [_Tools, orders])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Orders.AppModule', so nothing that project 'Shop.Orders'");
    }

    [Fact]
    public void should_ask_for_the_module_of_the_host_itself_only_beside_a_package_that_reads_it()
    {
        var source = _HostSource() + "public sealed class Printer : Shop.IPlugin<int>;";
        const string plugin = "namespace Shop; public interface IPlugin<T>;";
        var contracts = HostTestProjects.Library("Shop.Contracts", plugin, property: "");

        HostTestProjects.Host(source, [_Tools, contracts], generator: _UsedByTwo).Should().BeEmpty();
        HostTestProjects
            .Host(source, [_Tools, contracts, _Permissions], generator: _UsedByTwo)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                "HA021: Nobody adds the module 'Shop.Host.AppModule', so the start does not check the permissions"
            );
    }

    [Fact]
    public void should_accept_the_module_where_it_is_added_beside_no_package_that_reads_it()
    {
        HostTestProjects
            .Host(_HostSource(".AddModule<Shop.Orders.AppModule>()"), [_Tools, _Orders(_UsedByTwo)])
            .Should()
            .BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_still_report_an_unhandled_request_of_a_project_whose_module_the_host_leaves_out(bool isRead)
    {
        // given - no package reads the module, or one does and the host leaves it out on purpose
        const string exemption = """
            [assembly: HostCheckExemption("HA021", typeof(Shop.Orders.AppModule), "It checks its keys elsewhere.")]

            """;
        var orders = _Orders(
            _UsedByTwo,
            """
            namespace Shop.Orders
            {
                public sealed record Place : IRequest;
                public static class Sender { public static ValueTask Go(ISender sender) => sender.Send(new Place()); }
            }
            """
        );

        // when
        var reports = isRead
            ? HostTestProjects.Host(exemption + _HostSource(), [_Tools, orders, _Permissions])
            : HostTestProjects.Host(_HostSource(), [_Tools, orders]);

        // then
        reports
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA022: The request 'Shop.Orders.Place' is sent by 'Shop.Orders'");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void should_ask_for_a_module_that_holds_only_topics_beside_messaging_alone(bool hasMessaging)
    {
        // given
        var contracts = HostTestProjects.Library(
            "Shop.Contracts",
            """
            namespace Shop.Contracts;
            public sealed record Placed(int Id);
            public static class Topics
            {
                public static readonly CommittedTopic<Placed> Placed = new("orders.placed", consumedElsewhere: true);
            }
            """
        );

        // when
        var reports = HostTestProjects.Host(
            _HostSource(),
            hasMessaging ? [_Tools, contracts, _Package("Headless.Messaging")] : [_Tools, contracts]
        );

        // then
        if (!hasMessaging)
        {
            reports.Should().BeEmpty();

            return;
        }

        reports
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                "HA021: Nobody adds the module 'Shop.Contracts.AppModule', so this host does not know the topics that project 'Shop.Contracts' declares: a consumer of its messages stops the start, and a save that raises one as an integration event throws: add it where the host registers its services, with services.AddModule<Shop.Contracts.AppModule>()"
            );
    }

    [Fact]
    public void should_say_what_every_package_that_a_section_names_loses()
    {
        ModuleUse.All.Select(use => use.Assembly).Should().OnlyHaveUniqueItems();
        ModuleUse.All.Should().AllSatisfy(use => use.Loss.Should().Contain("'{0}'"));
    }

    // It adds another module, because a project that adds none is no host.
    private static string _HostSource(string statement = "") =>
        $"new ServiceCollection().AddModule<Shop.Tools.AppModule>(){statement};\n";

    private static MetadataReference _Orders(AppModuleGenerator generator, string more = "") =>
        HostTestProjects.Library("Shop.Orders", _Plugin + more, generator: generator);

    private static AppModuleGenerator _Generator(params string[] usedBy) =>
        new([.. AppModuleGenerator.Sections, new PluginSection(hasSource: true, usedBy)]);

    /// <summary>A package that states no facts, as the ones that own a setup method do.</summary>
    private static MetadataReference _Package(string name) =>
        HostTestProjects.Library(name, "public static class Setup;", property: "");
}
