// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>Covers the line that exempts one subject from one check, and the report of a line that says nothing (HA024).</summary>
public sealed partial class HostCheckExemptionTests : TestBase
{
    private const string _Add = "new ServiceCollection().AddModule<Shop.Orders.AppModule>();";

    private static readonly MetadataReference _Orders = HostTestProjects.Library(
        "Shop.Orders",
        "namespace Shop.Orders; public sealed record PlaceOrder : IRequest;" + HostTestProjects.Handler("PlaceOrder")
    );

    private static readonly MetadataReference _Reports = HostTestProjects.Library(
        "Shop.Reports",
        "namespace Shop.Reports; public sealed record MakeReport : IRequest;" + HostTestProjects.Handler("MakeReport")
    );

    [Theory]
    [InlineData("typeof(Shop.Reports.AppModule)")]
    [InlineData("\"Shop.Reports.AppModule\"")]
    public void should_silence_one_check_for_one_subject(string subject)
    {
        var exemption = $"[assembly: HostCheckExemption(\"HA021\", {subject}, \"The reports host runs it.\")]\n";
        var other = HostTestProjects.Library(
            "Shop.Audit",
            "namespace Shop.Audit; public sealed record Audit : IRequest;" + HostTestProjects.Handler("Audit")
        );

        HostTestProjects.Host(exemption + _Add, [_Orders, _Reports]).Should().BeEmpty();
        HostTestProjects
            .Host(exemption + _Add, [_Orders, _Reports, other])
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA021: Nobody adds the module 'Shop.Audit.AppModule'");
    }

    [Theory]
    [InlineData("typeof(AppModule)", "using Shop.Host;\n")]
    [InlineData("typeof(Own)", "using Own = Shop.Host.AppModule;\n")]
    [InlineData("typeof(Shop.Host.AppModule)", "")]
    [InlineData("typeof(global::Shop.Host.AppModule)", "")]
    public void should_exempt_the_own_module_of_the_host(string subject, string usings)
    {
        // given the host's module, named in each way C# allows
        var source = $$"""
            {{usings}}[assembly: HostCheckExemption("HA021", {{subject}}, "The handlers are for another host.")]
            {{_Add}}
            public sealed record Ping : IRequest;
            {{HostTestProjects.Handler("Ping")}}
            """;

        HostTestProjects.Host(source, [_Orders]).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "\"HA021\", typeof(Shop.Orders.AppModule), \"Not needed.\"",
        "HA024: The exemption of 'Shop.Orders.AppModule' from HA021 says nothing: the check reports nothing of that name; delete the line, or it hides the next mistake there"
    )]
    [InlineData(
        "\"HA021\", \"Shop.Gone.AppModule\", \"It was deleted.\"",
        "HA024: The exemption of 'Shop.Gone.AppModule' from HA021 says nothing: the check reports nothing of that name; delete the line, or it hides the next mistake there"
    )]
    [InlineData(
        "\"HA005\", typeof(Shop.Orders.AppModule), \"Wrong ID.\"",
        "HA024: The exemption of 'Shop.Orders.AppModule' from HA005 says nothing: no host check has that ID, only HA020, HA021, HA022, HA023, HA033, HA034, HA035; correct the ID or delete the line"
    )]
    public void should_report_an_exemption_that_excuses_nothing(string arguments, string expected)
    {
        var source = $"[assembly: HostCheckExemption({arguments})]\n{_Add}";

        HostTestProjects.Host(source, [_Orders]).Should().Equal(expected);
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"  \"")]
    public void should_report_an_empty_reason_and_still_exempt(string reason)
    {
        var source = $"[assembly: HostCheckExemption(\"HA021\", typeof(Shop.Reports.AppModule), {reason})]\n{_Add}";

        HostTestProjects
            .Host(source, [_Orders, _Reports])
            .Should()
            .Equal(
                "HA024: The exemption of 'Shop.Reports.AppModule' from HA021 says nothing: its reason is empty; say why the finding is deliberate, or delete the line"
            );
    }

    [Fact]
    public void should_report_an_exemption_in_a_project_that_is_no_host()
    {
        HostTestProjects
            .Host(
                "[assembly: HostCheckExemption(\"HA021\", typeof(Shop.Reports.AppModule), \"Not here.\")]",
                [_Orders, _Reports],
                kind: OutputKind.DynamicallyLinkedLibrary
            )
            .Should()
            .Equal(
                "HA024: The exemption of 'Shop.Reports.AppModule' from HA021 says nothing: the host checks do not run in this project, which neither adds a module nor calls UseHeadless(), is a library, or is a test project; delete the line"
            );
    }

    [Fact]
    public void should_read_the_written_name_of_a_type_that_does_not_exist_yet()
    {
        // given a subject that another generator would write, so the compiler cannot resolve it while this one runs
        const string source =
            $"[assembly: HostCheckExemption(\"HA021\", typeof(global::Shop.Gone.Written), \"It is written.\")]\n{_Add}";

        // when
        var driver = HostTestProjects.Drive(
            HostTestProjects.Compile("Shop.Host", source, [_Orders], OutputKind.ConsoleApplication),
            out _
        );

        // then
        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle()
            .Which.GetMessage(System.Globalization.CultureInfo.InvariantCulture)
            .Should()
            .StartWith("The exemption of 'Shop.Gone.Written' from HA021 says nothing");
    }

    [Fact]
    public void should_report_a_mistake_at_the_line_of_the_exemption()
    {
        var source = $"\n[assembly: HostCheckExemption(\"HA021\", \"Gone\", \"It was deleted.\")]\n{_Add}";
        var driver = HostTestProjects.Drive(
            HostTestProjects.Compile("Shop.Host", source, [_Orders], OutputKind.ConsoleApplication),
            out _
        );

        var diagnostic = driver.GetRunResult().Diagnostics.Should().ContainSingle().Subject;

        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic.Location.GetLineSpan().Path.Should().Be("Shop.Host.cs");
        diagnostic.Location.GetLineSpan().StartLinePosition.Line.Should().Be(1);
    }

    public static TheoryData<string, string> Subjects =>
        new()
        {
            { "public sealed record Nested : IRequest;", "Outer.Nested" },
            { "public sealed record Page<T> : IRequest;", "Outer.Page<int>" },
            { "public sealed record Page<T> : IRequest;", "Outer.Page<System.Collections.Generic.List<string[]>>" },
            { "public sealed record Page<T> : IRequest;", "Outer.Page<(int First, string? Second)>" },
            { "public sealed record @event : IRequest;", "Outer.@event" },
            { "public sealed class @class { public sealed record @new : IRequest; }", "Outer.@class.@new" },
        };

    [Theory]
    [MemberData(nameof(Subjects))]
    public void should_print_a_line_that_compiles_and_exempts_a_type(string declaration, string request)
    {
        // given
        var library = HostTestProjects.Library(
            "Shop.namespace",
            $$"""
            namespace Shop.@namespace;
            public static class Outer { {{declaration}} }
            public static class Sender { public static ValueTask Go(ISender sender) => sender.Send(new {{request}}()); }
            """
        );

        _PastesTheLine(_Add, [_Orders, library], "HA022");
    }

    [Theory]
    [InlineData("say \\\"now\\\"")]
    [InlineData("back\\\\slash")]
    [InlineData("tab\\tand {0} brace")]
    public void should_print_a_line_that_compiles_and_exempts_a_name(string identity)
    {
        // given a job that has two owners, by a name with characters that a string literal escapes
        MetadataReference project(string name) =>
            HostTestProjects.Library(
                name,
                $$"""
                [assembly: ModuleManifest(1, Module = typeof({{name}}.AppModule))]
                [assembly: ModuleFact("job", typeof({{name}}.AppModule), Identity = "{{identity}}")]
                namespace {{name}} { public sealed class AppModule : IModule { public static void Register(IServiceCollection services) { } } }
                """,
                module: ""
            );

        _PastesTheLine(
            "new ServiceCollection().AddModule<One.AppModule>().AddModule<Two.AppModule>();",
            [project("One"), project("Two")],
            "HA020"
        );
    }

    // Reads the line from the message, as a developer does, and builds the host with it.
    private static void _PastesTheLine(string source, MetadataReference[] references, string id)
    {
        var reported = HostTestProjects.Host(source, references);
        var line = Line.Match(reported.Should().ContainSingle(message => message.StartsWith(id)).Subject).Value;

        line.Should().NotBeEmpty();
        HostTestProjects.Host($"{line}\n{source}", references).Should().BeEmpty();
    }

    [GeneratedRegex(@"\[assembly: .*\)\]$", RegexOptions.Singleline | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex Line { get; }
}
