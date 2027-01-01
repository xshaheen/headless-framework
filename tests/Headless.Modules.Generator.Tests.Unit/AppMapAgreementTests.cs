// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection.Metadata;
using Headless.AppMap.Generator;
using Headless.Modules.Generator;
using Headless.Modules.Generator.Host;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Emit;

namespace Tests;

/// <summary>
/// The host checks read facts with the compiler, and the app map reads them from the file. Both must see the same.
/// </summary>
public sealed class AppMapAgreementTests : TestBase
{
    private static readonly ImmutableHashSet<string> _Kinds =
    [
        "bus-consumer",
        "domain-event-handler",
        "job",
        "module-added",
        "request-handler",
        "request-sent",
        "responder",
        "validator",
    ];

    [Fact]
    public void should_read_the_same_facts_as_the_host_checks()
    {
        // given a project the generator ran in, a package that adds itself, one of a newer format, and one with no facts
        var orders = HostTestProjects.Library(
            "Orders",
            $$"""
            namespace Orders;

            public sealed record Page<T>;
            public sealed record Place : IRequest;
            public sealed record Find(int? Id) : IRequest<Result<Page<(int, string[])>>>;

            public static class Outer { public sealed record Nested : IRequest; }

            {{HostTestProjects.Handler("Place")}}
            {{HostTestProjects.Handler("Outer.Nested", "NestedHandler", "internal")}}

            public sealed class FindHandler : IRequestHandler<Find, Result<Page<(int, string[])>>>
            {
                public ValueTask<Result<Page<(int, string[])>>> HandleAsync(Find request, CancellationToken cancellationToken) => default;
            }

            [Job("orders.sweep")]
            public sealed class Sweep : IJob
            {
                public ValueTask<Result> HandleAsync(JobContext context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
            }

            public static class Calls
            {
                public static ValueTask Send(ISender sender) => sender.Send(new Place());

                public static void Add(IServiceCollection services) => services.AddModule<Orders.AppModule>();
            }
            """
        );
        MetadataReference[] references =
        [
            orders,
            _State(
                "Written",
                """
                [assembly: ModuleManifest(1, Module = typeof(Written.AppModule))]
                [assembly: ModuleFact("module-added", typeof(Orders.AppModule))]
                [assembly: ModuleFact("module-added", typeof(Written.AppModule))]
                [assembly: ModuleFact("validator", typeof(Written.Open<>.Row<,>), Identity = "a", Related = typeof(nint?[]))]
                [assembly: ModuleFact("validator", typeof(Written.Open<uint>.Row<long, object>[][,]))]
                [assembly: ModuleFact("validator", typeof(((int, int, int, int, int, int), (int, int, int, int, int, int), (int, int, int, int, int, int), string)))]
                [assembly: ModuleFact("validator", null!)]
                [assembly: ModuleFact("job", typeof(string), Identity = null, Related = null)]
                [assembly: ModuleFacts("validator", typeof(Written.Open<>.Row<,>), typeof(int?[]), null!, typeof(string))]
                [assembly: ModuleFacts("validator")]
                [assembly: ModuleFacts("validator", null!)]
                [assembly: ModuleFacts("nobody-asks", typeof(string))]
                [assembly: ModuleFactPairs("request-handler", typeof(Orders.Place), typeof(string), typeof(Orders.Find), typeof(Written.Open<int>))]
                [assembly: ModuleFactPairs("request-handler", null!, typeof(string), typeof(long), null!)]
                [assembly: ModuleFactPairs("request-handler", typeof(Orders.Place), typeof(string), typeof(uint))]
                namespace Written { public class AppModule; public class Open<T> { public class Row<TKey, TValue>; } }
                """,
                orders
            ),
            _State("Newer", """[assembly: ModuleManifest(2)][assembly: ModuleFact("job", typeof(string))]"""),
            _State("Older", """[assembly: ModuleManifest(0)][assembly: ModuleFact("job", typeof(string))]"""),
            _State("NoManifest", """[assembly: ModuleFact("job", typeof(string))]"""),
        ];
        var host = HostTestProjects.Compile("Host", "return;", references, OutputKind.ConsoleApplication);

        // when
        var checks = HostProjectReader.Read(host, _Kinds, AbortToken);
        var map = references
            .Select(_ReadFile)
            .OfType<DeclaringProject>()
            .OrderBy(project => project.Name, StringComparer.Ordinal)
            .ToList();

        // then
        map.Select(_Describe).Should().Equal(checks.Select(_Describe));
        map.Select(project => project.Name).Should().Equal("Newer", "Older", "Orders", "Written");
        map.Single(project => project.Name is "Orders").Facts.Should().HaveCountGreaterThan(4);
        FactReader.FactFormat.Should().Be(ModuleSource.FactFormat);
        FactReader.ModuleAdded.Should().Be(HostFactKinds.ModuleAdded);
    }

    [Fact]
    public void should_read_the_same_facts_from_the_reference_assembly_of_a_host()
    {
        // given a host whose own classes are internal
        HostTestProjects.Drive(
            HostTestProjects.Compile(
                "Shop.Host",
                $$"""
                IServiceCollection services = new ServiceCollection();
                services.AddModule<Shop.Host.AppModule>();
                ISender sender = null!;
                await sender.Send(new Refresh());

                internal sealed record Place : IRequest;
                internal sealed record Refresh : IRequest;
                internal sealed record Placed(int Id);

                {{HostTestProjects.Handler("Place", "PlaceHandler", "internal")}}

                [BusConsumer("shop.on-placed")]
                internal sealed class OnPlaced : IConsume<Placed>
                {
                    public ValueTask<Result> HandleAsync(ConsumeContext<Placed> context, CancellationToken cancellationToken) => ValueTask.FromResult(Result.Success);
                }
                """,
                [MetadataReference.CreateFromFile(typeof(Headless.Reliability.FailurePolicy).Assembly.Location)],
                OutputKind.ConsoleApplication
            ),
            out var host
        );

        // when
        var compiled = _Emit(host);
        var reference = _Emit(host, new EmitOptions(metadataOnly: true, includePrivateMembers: false));

        // then the tool reads one as the other, and as the host checks of a project that references the host
        var expected = _Describe(_ReadFile(compiled)!);
        _Describe(_ReadFile(reference)!).Should().Be(expected);
        HostProjectReader
            .Read(
                HostTestProjects.Compile("Other", "return;", [reference], OutputKind.ConsoleApplication),
                _Kinds,
                AbortToken
            )
            .Select(_Describe)
            .Should()
            .Equal(expected);
        _ReadFile(reference)!
            .Facts.Select(fact => fact.Kind)
            .Should()
            .BeEquivalentTo("bus-consumer", "module-added", "request-handler", "request-sent");
    }

    [Fact]
    public void should_show_every_declared_key_as_one_line_with_the_class_that_holds_it()
    {
        // given - keys that generated code cannot name the class of, in a private and in a file class
        var contracts = HostTestProjects.Library(
            "Shop.Contracts",
            """
            using Headless.Features;
            using Headless.Permissions;
            using Headless.Settings;

            namespace Shop.Contracts;

            public static class Keys
            {
                public static readonly Feature<bool> Export = new("Reports.Export");
                public static readonly Setting<int> PageSize = new("Orders.PageSize", SettingScope.Tenant);
                public static readonly Permission Edit = new("Orders.Edit");
                public static class Nested { public static readonly Permission Read = new("Orders.Read"); }
                private static class Hidden { public static readonly Permission Purge = new("Orders.Purge"); }
            }

            public static class Keys<T> { public static readonly Permission Of = new("Orders.Of"); }
            file static class Local { public static readonly Permission Drop = new("Orders.Drop"); }
            """
        );

        // when
        var lines = _ReadFile(contracts)!.Facts.Select(FactText.Of);

        // then
        lines
            .Should()
            .BeEquivalentTo(
                "permission \"Orders.Edit\": Shop.Contracts.Keys",
                "permission \"Orders.Purge\": Shop.Contracts.Keys",
                "permission \"Orders.Read\": Shop.Contracts.Keys.Nested",
                "permission \"Orders.Of\": Shop.Contracts.Keys<>",
                "setting \"Orders.PageSize\": Shop.Contracts.Keys",
                "feature \"Reports.Export\": Shop.Contracts.Keys",
                "module used by \"Headless.Permissions\": Shop.Contracts.AppModule",
                "module used by \"Headless.Settings\": Shop.Contracts.AppModule",
                "module used by \"Headless.Features\": Shop.Contracts.AppModule"
            );
    }

    private static PortableExecutableReference _State(
        string name,
        string source,
        params MetadataReference[] references
    ) => _Emit(HostTestProjects.Compile(name, source, references, OutputKind.DynamicallyLinkedLibrary, module: ""));

    private static PortableExecutableReference _Emit(Compilation project, EmitOptions? options = null)
    {
        using var image = new MemoryStream();
        var emitted = project.Emit(image, options: options);
        emitted.Success.Should().BeTrue(string.Join(Environment.NewLine, emitted.Diagnostics));

        return MetadataReference.CreateFromImage(image.ToArray(), filePath: project.AssemblyName + ".dll");
    }

    private static DeclaringProject? _ReadFile(MetadataReference reference)
    {
        var assembly = (AssemblyMetadata)((PortableExecutableReference)reference).GetMetadata();

        return FactReader.Read(assembly.GetModules()[0].GetMetadataReader());
    }

    private static string _Describe(DeclaringProject project) =>
        _Describe(
            project.Name,
            project.Module is null ? null : TypeText.Of(project.Module),
            project.UnreadableFormat,
            project
                .Facts.Where(fact => _Kinds.Contains(fact.Kind))
                .Select(fact =>
                    $"{fact.Kind} {TypeText.Of(fact.Subject)} {fact.Identity} {(fact.Related is null ? null : TypeText.Of(fact.Related))}"
                )
        );

    private static string _Describe(HostProject project) =>
        _Describe(
            project.Name,
            project.Module?.Name,
            project.UnreadableFormat,
            project.Facts.Select(fact => $"{fact.Kind} {fact.Subject.Name} {fact.Identity} {fact.Related?.Name}")
        );

    private static string _Describe(string name, string? module, string? format, IEnumerable<string> facts) =>
        $"{name} {module} {format}\n{string.Join('\n', facts)}";
}
