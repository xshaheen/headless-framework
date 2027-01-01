// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.AppMap.Generator;
using Headless.Testing.Tests;

namespace Tests;

public sealed class AppMapToolTests : TestBase
{
    private const string _Header = """
        # What this host and the projects it references declare, one line for each declaration.
        # The build writes it and fails when it is out of date. Update it with: dotnet build -p:UpdateAppMap=true


        """;

    private const string _Host = """
        [assembly: ModuleManifest(1)]
        [assembly: ModuleFact("module-added", typeof(Orders))]
        public sealed class Orders;
        """;

    private const string _Orders = """
        [assembly: ModuleManifest(1, Module = typeof(Orders.AppModule))]
        [assembly: ModuleFact("job", typeof(Orders.Sweep), Identity = "orders.sweep")]
        [assembly: ModuleFact("bus-consumer", typeof(Orders.OnPlaced), Identity = "orders.on-placed", Related = typeof(Orders.Placed))]
        namespace Orders
        {
            public sealed class AppModule;
            public sealed class Placed;
            internal sealed class Sweep;
            internal sealed class OnPlaced;
        }
        """;

    private readonly AppMapWorkspace _app = new();

    protected override ValueTask DisposeAsyncCore()
    {
        _app.Dispose();

        return base.DisposeAsyncCore();
    }

    [Fact]
    public void should_write_one_line_for_each_declaration_in_the_words_of_a_reviewer()
    {
        // given one of each kind of fact that the packages state
        _app.Library(
            "Shop.Orders",
            """
            [assembly: ModuleManifest(1, Module = typeof(Shop.Orders.AppModule))]
            [assembly: ModuleFact("endpoint-group", typeof(Shop.Orders.Endpoints))]
            [assembly: ModuleFact("job", typeof(Shop.Orders.Sweep), Identity = "orders.sweep")]
            [assembly: ModuleFact("job", typeof(Shop.Orders.Remind), Identity = "orders.remind", Related = typeof(Shop.Orders.Reminder))]
            [assembly: ModuleFact("bus-consumer", typeof(Shop.Orders.OnPlaced), Identity = "orders.on-placed", Related = typeof(Shop.Orders.Placed))]
            [assembly: ModuleFact("queue-consumer", typeof(Shop.Orders.OnPlaced), Identity = "orders.work", Related = typeof(Shop.Orders.Placed))]
            [assembly: ModuleFact("responder", typeof(Shop.Orders.Prices), Identity = "orders.price", Related = typeof(Headless.Messaging.IRespond<int, decimal>))]
            [assembly: ModuleFactPairs(
                "request-handler",
                typeof(Shop.Orders.Place), typeof(Headless.Mediator.IRequestHandler<Shop.Orders.Order, Headless.Primitives.Result>),
                typeof(Shop.Orders.Find), typeof(Headless.Mediator.IRequestHandler<int, Headless.Primitives.Result<Shop.Orders.Order>>)
            )]
            [assembly: ModuleFact("domain-event-handler", typeof(Shop.Orders.Audit<>))]
            [assembly: ModuleFact("validator", typeof(Shop.Orders.OrderRules), Related = typeof(Shop.Orders.Order))]
            [assembly: ModuleFact("permission-definition-provider", typeof(Shop.Orders.Permissions))]
            namespace Shop.Orders
            {
                public sealed class AppModule;
                class Endpoints; class Sweep; class Remind; class Reminder; class OnPlaced; class Placed; class Prices;
                class Place; class Find; class Order; class Audit<T>; class OrderRules; class Permissions;
            }
            namespace Headless.Messaging { interface IRespond<T, TResponse>; }
            namespace Headless.Mediator { interface IRequestHandler<T, TResponse>; }
            namespace Headless.Primitives { class Result; class Result<T>; }
            """
        );
        _app.Host(
            "Shop.Host",
            """
            [assembly: ModuleManifest(1)]
            [assembly: ModuleFact("module-added", typeof(Shop.Host.Added))]
            [assembly: ModuleFact("request-sent", typeof(int))]
            [assembly: ModuleFacts("request-handled", typeof(string), typeof(long))]
            [assembly: ModuleFact("message-declared", typeof(string))]
            [assembly: ModuleFact("message-declared", typeof(Headless.Messaging.Topic<>))]
            [assembly: ModuleFact("message-subscribed", typeof(string))]
            [assembly: ModuleFact("message-subscribed", typeof(Headless.Messaging.Topic<>))]
            namespace Shop.Host { public sealed class Added; }
            namespace Headless.Messaging { public abstract class Topic<T>; }
            """
        );

        // when
        var result = _app.Run(isUpdate: true);

        // then
        result.Should().Be((0, ""));
        _app.Map.Should()
            .Be(
                _Header
                    + """
                    Shop.Host
                      adds module: Shop.Host.Added
                      configures any message: Headless.Messaging.Topic<>
                      configures message: string
                      handles request, registered by hand: long
                      handles request, registered by hand: string
                      sends request: int
                      subscribes to any message, at run time: Headless.Messaging.Topic<>
                      subscribes to message, at run time: string

                    Shop.Orders
                      bus consumer "orders.on-placed": Shop.Orders.OnPlaced for Shop.Orders.Placed
                      domain event handler: Shop.Orders.Audit<>
                      endpoint group: Shop.Orders.Endpoints
                      job "orders.remind": Shop.Orders.Remind for Shop.Orders.Reminder
                      job "orders.sweep": Shop.Orders.Sweep
                      permission definition provider: Shop.Orders.Permissions
                      queue consumer "orders.work": Shop.Orders.OnPlaced for Shop.Orders.Placed
                      request handler: Shop.Orders.Find for int, returns Shop.Orders.Order
                      request handler: Shop.Orders.Place for Shop.Orders.Order
                      responder "orders.price": Shop.Orders.Prices for int, returns decimal
                      validator: Shop.Orders.OrderRules for Shop.Orders.Order

                    """
            );
        _app.Output.Should().Be(_app.Map);
        _app.Run().Should().Be((0, ""));
    }

    [Fact]
    public void should_write_a_type_as_csharp_does()
    {
        // given
        _app.Host(
            "Shop.Host",
            """
            using System.Collections.Generic;
            [assembly: ModuleManifest(1)]
            [assembly: ModuleFact("module-added", typeof(Plain))]
            [assembly: ModuleFact("domain-event-handler", typeof(Page<int?>.Row<string, List<long>>.Cell))]
            [assembly: ModuleFact("domain-event-handler", typeof(Page<>.Row<,>))]
            [assembly: ModuleFact("domain-event-handler", typeof(Page<int>[][,]))]
            [assembly: ModuleFact("domain-event-handler", typeof((nint, object)))]
            [assembly: ModuleFact("domain-event-handler", typeof(int*))]
            class Plain;
            class Page<T> { public class Row<TKey, TValue> { public class Cell; } }
            """
        );

        // when
        _app.Run(isUpdate: true);

        // then
        _app.Map.Should()
            .EndWith(
                """
                Shop.Host
                  adds module: Plain
                  domain event handler: Page<,>.Row<,>
                """.Replace("Page<,>", "Page<>", StringComparison.Ordinal)
                    + """

                      domain event handler: Page<int>[][,]
                      domain event handler: Page<int?>.Row<string, System.Collections.Generic.List<long>>.Cell
                      domain event handler: System.ValueTuple<nint, object>
                      domain event handler: int*

                    """
            );
    }

    [Fact]
    public void should_print_a_kind_and_a_property_it_does_not_know_as_a_plain_line()
    {
        // given what a newer package states
        var newer = _app.Compile(
            "Headless.Checks",
            """
            using System;
            namespace Headless.Hosting
            {
                public sealed class ModuleManifestAttribute(int factFormat) : Attribute;

                [AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
                public sealed class ModuleFactAttribute(string kind, Type subject) : Attribute
                {
                    public string Identity { get; set; }
                    public Type Related { get; set; }
                    public string Member { get; set; }
                    public bool Cached { get; set; }
                    public int Order { get; set; }
                    public Type Owner { get; set; }
                }
            }
            """,
            typeof(object).Assembly.Location
        );
        _app.Library(
            "Shop.Orders",
            """
            [assembly: ModuleManifest(1)]
            [assembly: ModuleFact("committed-topic", typeof(Shop.Orders.Topics), Identity = "orders", Related = typeof(Shop.Orders.Placed), Member = "Placed", Cached = true)]
            [assembly: ModuleFact("signal-topic", typeof(Shop.Orders.Topics), Identity = "a \"b\"\n\\c", Owner = typeof(Shop.Orders.Placed), Order = 2, Cached = false)]
            namespace Shop.Orders { class Topics; class Placed; }
            """,
            newer
        );
        _app.Host("Shop.Host", _Host);

        // when
        _app.Run(isUpdate: true);

        // then
        _app.Map.Should()
            .EndWith(
                """
                Shop.Orders
                  committed topic "orders": Shop.Orders.Topics.Placed for Shop.Orders.Placed, cached
                  signal topic "a \"b\"\u000a\\c": Shop.Orders.Topics, not cached, order 2, owner Shop.Orders.Placed

                """
            );
    }

    [Fact]
    public void should_name_a_project_whose_facts_have_another_format()
    {
        _app.Library("Shop.Orders", _Orders.Replace("ModuleManifest(1", "ModuleManifest(2", StringComparison.Ordinal));
        _app.Host("Shop.Host", _Host);

        _app.Run(isUpdate: true).ExitCode.Should().Be(0);

        _app.Map.Should()
            .EndWith(
                """
                Shop.Orders
                  declares in format 2, which the Headless packages of this host cannot read

                """
            );
    }

    [Fact]
    public void should_leave_out_a_reference_that_declares_nothing()
    {
        // given a project with no module, one with a module and no facts, and a file that is no .NET assembly
        _app.Library("Shop.Plain", "public sealed class Plain;");
        _app.Library("Shop.Empty", "[assembly: ModuleManifest(1)]");
        _app.Reference(_WriteNative());
        _app.Host("Shop.Host", _Host);

        _app.Run(isUpdate: true).Should().Be((0, ""));

        _app.Map.Should().Be(_Header + "Shop.Host\n  adds module: Orders\n");
    }

    [Fact]
    public void should_not_depend_on_the_order_of_the_references()
    {
        _app.Library("Shop.Orders", _Orders);
        _app.Library("Shop.Billing", _Orders);
        _app.Host("Shop.Host", _Host);
        _app.Run(isUpdate: true);

        _app.ReverseReferences().Run().Should().Be((0, ""));

        _app.Map.IndexOf("Shop.Billing", StringComparison.Ordinal)
            .Should()
            .BeLessThan(_app.Map.IndexOf("Shop.Host", StringComparison.Ordinal));
    }

    [Fact]
    public void should_accept_a_rename_of_what_no_line_shows()
    {
        _app.Library("Shop.Orders", _Orders);
        _app.Host("Shop.Host", _Host);
        _app.Run(isUpdate: true);

        _app.Host("Shop.Host", _Host + "\ninternal sealed class Renamed { private void Method() { } }");

        _app.Run().Should().Be((0, ""));
    }

    [Theory]
    [InlineData("\r\n", "")]
    [InlineData("\r\n", "\uFEFF")]
    public void should_accept_the_line_endings_and_the_byte_order_mark_of_an_editor(string ending, string mark)
    {
        // given
        _app.Library("Shop.Orders", _Orders);
        _app.Host("Shop.Host", _Host);
        _app.Run(isUpdate: true);
        var edited = mark + _app.Map.Replace("\n", ending, StringComparison.Ordinal);
        File.WriteAllText(_app.MapPath, edited);

        // when, then an update leaves an equal file alone too
        _app.Run().Should().Be((0, ""));
        _app.Run(isUpdate: true).Should().Be((0, ""));
        File.ReadAllBytes(_app.MapPath).Should().Equal(System.Text.Encoding.UTF8.GetBytes(edited));
    }

    [Fact]
    public void should_say_what_changed_and_how_to_update_the_file()
    {
        // given
        _app.Library("Shop.Orders", _Orders);
        _app.Host("Shop.Host", _Host);
        _app.Run(isUpdate: true);
        var committed = _app.Map;

        // when a consumer takes another name
        _app.Compile("Shop.Orders", _Orders.Replace("orders.on-placed", "orders.placed", StringComparison.Ordinal));
        var (exitCode, text) = _app.Run();

        // then
        exitCode.Should().NotBe(0);
        text.Should()
            .Be(
                """
                AppMap.txt is not what Shop.Host.csproj and the projects it references declare.
                - Shop.Orders: bus consumer "orders.on-placed": Orders.OnPlaced for Orders.Placed
                + Shop.Orders: bus consumer "orders.placed": Orders.OnPlaced for Orders.Placed
                If you meant this change, run 'dotnet build "/src/Shop/Shop.Host.csproj" -p:UpdateAppMap=true' and commit AppMap.txt.

                """
            );
        _app.Map.Should().Be(committed);

        // and when the developer runs it, one line is another
        _app.Run(isUpdate: true).Should().Be((0, ""));
        _app.Map.Split('\n').Except(committed.Split('\n'), StringComparer.Ordinal).Should().ContainSingle();
        _app.Run().Should().Be((0, ""));
    }

    [Fact]
    public void should_name_the_framework_of_a_host_that_has_several_and_the_way_to_give_it_its_own_file()
    {
        _app.Host("Shop.Host", _Host);
        File.WriteAllText(_app.MapPath, "");

        _app.Run(framework: "net11.0")
            .Text.Should()
            .StartWith("AppMap.txt is not what Shop.Host.csproj and the projects it references declare for net11.0.\n")
            .And.EndWith("set HeadlessAppMapPath in the project file to give it a file of its own.\n");
    }

    [Theory]
    [InlineData("Release", "\" -c Release -p:UpdateAppMap=true'")]
    [InlineData("Debug", "\" -p:UpdateAppMap=true'")]
    [InlineData("", "\" -p:UpdateAppMap=true'")]
    public void should_name_the_command_for_the_configuration_that_failed(string configuration, string command)
    {
        _app.Host("Shop.Host", _Host);
        File.WriteAllText(_app.MapPath, "");

        _app.Run(configuration: configuration).Text.Should().Contain(command).And.NotContain("HeadlessAppMapPath");
    }

    [Fact]
    public void should_show_a_character_in_a_name_that_nobody_can_see()
    {
        _app.Host(
            "Shop.Host",
            "[assembly: ModuleFact(\"job\", typeof(Orders), Identity = \"a\\n\\u2028\\u2029\\u202eb\")]\n" + _Host
        );

        _app.Run(isUpdate: true).Should().Be((0, ""));

        _app.Map.Should().Contain("""  job "a\u000a\u2028\u2029\u202eb": Orders""");
        _app.Run().Should().Be((0, ""));
    }

    [Fact]
    public void should_shorten_a_long_list_of_changes_and_say_where_the_rest_is()
    {
        _app.Host(
            "Shop.Host",
            string.Concat(
                Enumerable
                    .Range(10, 24)
                    .Select(number => $"[assembly: ModuleFact(\"job\", typeof(Orders), Identity = \"job-{number}\")]\n")
            ) + _Host
        );
        File.WriteAllText(_app.MapPath, "");

        var text = _app.Run().Text;

        text.Split('\n').Count(line => line.StartsWith('+', StringComparison.Ordinal)).Should().Be(20);
        text.Should().Contain($"and 5 more. The whole map is in {_app.OutputPath}\n");
    }

    [Fact]
    public void should_say_that_only_a_comment_differs()
    {
        _app.Host("Shop.Host", _Host);
        _app.Run(isUpdate: true);
        File.WriteAllText(_app.MapPath, "# Ours\n" + _app.Map);

        _app.Run().Text.Should().Contain("Only the order, the spacing, or a comment differs.\n");
    }

    [Fact]
    public void should_ask_to_delete_the_file_of_a_test_project_or_a_library()
    {
        _app.Host("Shop.Host", _Host);
        File.WriteAllText(_app.MapPath, "");

        var (exitCode, text) = _app.Run(isUpdate: true, isApplication: false);

        exitCode.Should().NotBe(0);
        text.Should().Contain("Shop.Host.csproj is no host").And.EndWith("Delete the file.\n");
        _app.Map.Should().BeEmpty();
    }

    [Theory]
    [InlineData("[assembly: ModuleManifest(1)]", false)] // an executable that adds nothing
    [InlineData("", false)] // an executable with no facts at all
    [InlineData("", true)] // a referenced project adds the modules for the host
    public void should_know_a_host_by_the_modules_it_adds(string host, bool isHost)
    {
        // given a package that adds its own module, which makes nobody a host
        var package = _app.Compile(
            "Package",
            """
            [assembly: ModuleManifest(1, Module = typeof(Package.AppModule))]
            [assembly: ModuleFact("module-added", typeof(Package.AppModule))]
            namespace Package { public sealed class AppModule; }
            """
        );
        _app.Reference(package);

        if (isHost)
        {
            _app.Library(
                "Shop.Setup",
                """
                [assembly: ModuleManifest(1)]
                [assembly: ModuleFact("module-added", typeof(Package.AppModule))]
                """,
                references: package
            );
        }

        _app.Host("Shop.Host", host);

        // when an update of a whole solution reaches it
        var result = _app.Run(isUpdate: true);

        // then
        result.Should().Be((0, ""));
        File.Exists(_app.MapPath).Should().Be(isHost);
    }

    [Fact]
    public void should_not_treat_an_executable_as_a_host_when_a_referenced_library_adds_its_own_empty_or_handwritten_module()
    {
        // given a library whose manifest omits Module (empty generated or hand-written) while adding its own module
        _app.Library(
            "Package",
            """
            [assembly: ModuleManifest(1)]
            [assembly: ModuleFact("module-added", typeof(Package.OwnModule))]
            namespace Package { public sealed class OwnModule; }
            """
        );
        _app.Library("Shop.Orders", _Orders);
        _app.Host("Shop.Tool", "");

        // when an update of a whole solution reaches it
        var result = _app.Run(isUpdate: true);

        // then
        result.Should().Be((0, ""));
        File.Exists(_app.MapPath).Should().BeFalse();
    }

    [Fact]
    public void should_write_one_whole_file_when_several_builds_update_it()
    {
        _app.Library("Shop.Orders", _Orders);
        _app.Host("Shop.Host", _Host);

        Parallel.For(0, 32, _ => _app.Run(isUpdate: true).Should().Be((0, "")));

        _app.Run().Should().Be((0, ""));
        Directory.EnumerateFiles(Path.GetDirectoryName(_app.MapPath)!, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void should_write_into_a_folder_that_does_not_exist_yet()
    {
        var path = Path.Combine(Path.GetDirectoryName(_app.MapPath)!, "maps", "api", "AppMap.txt");

        MapFile.Write(path, "Shop.Host\n");

        MapFile.Read(path).Should().Be("Shop.Host\n");
    }

    [Fact]
    public void should_try_again_when_the_file_cannot_be_replaced_at_first()
    {
        // given something in the place of the file, as an open file is on Windows, that goes away after a moment
        Directory.CreateDirectory(_app.MapPath);

        // when
        MapFile.Write(_app.MapPath, "Shop.Host\n", wait: () => Directory.Delete(_app.MapPath));

        // then
        _app.Map.Should().Be("Shop.Host\n");
    }

    [Fact]
    public void should_give_up_and_clean_up_when_the_file_can_never_be_replaced()
    {
        // given
        Directory.CreateDirectory(_app.MapPath);
        var waits = 0;

        // when
        var write = () => MapFile.Write(_app.MapPath, "Shop.Host\n", wait: () => waits++);

        // then
        write
            .Should()
            .Throw<Exception>()
            .Which.Should()
            .Match(e => e is IOException || e is UnauthorizedAccessException);
        waits.Should().Be(9);
        Directory.EnumerateFiles(Path.GetDirectoryName(_app.MapPath)!, "*.tmp").Should().BeEmpty();
    }

    [Fact]
    public void should_fail_with_the_reason_when_it_cannot_read_an_assembly()
    {
        _app.Reference("missing.dll").Host("Shop.Host", _Host);

        var (exitCode, text) = _app.Run();

        exitCode.Should().NotBe(0);
        text.Should().StartWith("The app map failed: ").And.Contain("missing.dll").And.NotContain("   at ");
    }

    private string _WriteNative()
    {
        var path = Path.Combine(Path.GetDirectoryName(_app.MapPath)!, "native.dll");

        // The smallest file with the header of Windows and no metadata.
        var bytes = new byte[512];
        "MZ"u8.CopyTo(bytes);
        bytes[0x3C] = 0x40;
        "PE\0\0"u8.CopyTo(bytes.AsSpan(0x40));
        bytes[0x44] = 0x64;
        bytes[0x45] = 0x86;
        bytes[0x54] = 0xF0;
        bytes[0x58] = 0x0B;
        bytes[0x59] = 0x02;
        File.WriteAllBytes(path, bytes);

        return path;
    }
}
