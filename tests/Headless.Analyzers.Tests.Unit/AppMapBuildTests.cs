// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;
using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Proves what a developer sees of the app map, in hosts that restore the packages. Every path holds a space and the
/// name of a shell variable.
/// </summary>
[Collection<PackageFeedCollection>]
public sealed class AppMapBuildTests(AnalyzerDeliveryTests.PackageFeed feed) : TestBase
{
    private const string _Update = "-p:UpdateAppMap=true";

    private static readonly string _OrdersSource =
        "namespace Orders;\npublic sealed partial class AppModule : Headless.Hosting.IModule;\ninternal static class Hidden;\n"
        + _Job("Sweep", "orders.sweep");

    private const string _HostSource = """
        using Headless.Hosting;

        Microsoft.Extensions.DependencyInjection.IServiceCollection services = null!;
        services.AddModule<Orders.AppModule>();
        """;

    private static readonly string _HostWithJobSource =
        _HostSource
        + "\nservices.AddModule<Shop.Host.AppModule>();\n"
        + _Job("Open", "shop.open")
        + "\nnamespace Shop.Host { public sealed partial class AppModule : Headless.Hosting.IModule; }";

    [Fact]
    public async Task should_fail_the_build_until_the_committed_map_says_what_the_projects_declare()
    {
        // given a host and a project with a job, and no committed file
        var orders = await _WriteOrdersAsync();
        var host = await _WriteHostAsync("Shop Host", orders);
        var map = _InFolderOf(host, "AppMap.txt");
        var stamp = _InFolderOf(host, "obj/Debug/net11.0/Shop Host.AppMap.stamp");

        // when, then nothing is checked and nothing is written
        await _PassAsync(host);
        Directory
            .EnumerateFiles(Path.GetDirectoryName(host)!, "*AppMap*", SearchOption.AllDirectories)
            .Should()
            .BeEmpty();

        // when the developer asks for the file
        await _PassAsync(host, _Update);

        // then
        var committed = await File.ReadAllLinesAsync(map, AbortToken);
        committed
            .SkipWhile(line => line.Length > 0)
            .Should()
            .Equal(
                "",
                "Orders",
                "  job \"orders.sweep\": Orders.Sweep",
                "",
                "Shop Host",
                "  adds module: Orders.AppModule"
            );

        // then the whole map is beside the build output, under the name of the project
        File.Exists(_InFolderOf(host, "obj/Debug/net11.0/Shop Host.AppMap.txt")).Should().BeTrue();

        // when nothing changed, then the tool does not run
        await _PassAsync(host);
        var checkedAt = File.GetLastWriteTimeUtc(stamp);
        await _PassAsync(host);
        File.GetLastWriteTimeUtc(stamp).Should().Be(checkedAt);

        // when a change shows in no line
        await _WriteSourceAsync(orders, _OrdersSource.Replace("Hidden", "Renamed", StringComparison.Ordinal));
        await _PassAsync(host);

        // when a project declares one more job, then each build fails until the file has it
        await _WriteSourceAsync(orders, _OrdersSource + _Job("Clean", "orders.clean"));

        foreach (var output in new[] { await _FailAsync(host), await _FailAsync(host) })
        {
            output
                .Should()
                .Contain("AppMap.txt : error : AppMap.txt is not what Shop Host.csproj")
                .And.Contain("+ Orders: job \"orders.clean\": Orders.Clean")
                .And.Contain($"dotnet build \"{host}\" -p:UpdateAppMap=true")
                .And.NotContain("- Orders");
        }

        // when, then the update changes that one line
        await _PassAsync(host, _Update);
        var updated = await File.ReadAllLinesAsync(map, AbortToken);
        updated.Except(committed, StringComparer.Ordinal).Should().Equal("  job \"orders.clean\": Orders.Clean");
        updated.Should().HaveCount(committed.Length + 1);
        await _PassAsync(host);
    }

    [Fact]
    public async Task should_run_the_tool_for_an_edit_of_the_host_only_when_the_host_declares_something_else()
    {
        // given a host with a job of its own
        var host = await _WriteHostWithJobAsync();
        var stamp = _InFolderOf(host, "obj/Debug/net11.0/Shop.Host.AppMap.stamp");
        var assembly = _InFolderOf(host, "obj/Debug/net11.0/Shop.Host.dll");
        await _PassAsync(host, _Update);
        await _PassAsync(host);
        var checkedAt = File.GetLastWriteTimeUtc(stamp);

        // when a comment changes, and then the body of a method, then the host compiles and the tool does not run
        foreach (
            var source in new[]
            {
                _HostWithJobSource + "\n// A comment.",
                _HostWithJobSource.Replace("=> default", "=> new()", StringComparison.Ordinal),
            }
        )
        {
            var compiledAt = File.GetLastWriteTimeUtc(assembly);
            await _WriteSourceAsync(host, source);
            await _PassAsync(host);
            File.GetLastWriteTimeUtc(assembly).Should().BeAfter(compiledAt);
            File.GetLastWriteTimeUtc(stamp).Should().Be(checkedAt);
        }

        // when the host declares one more job
        await _WriteSourceAsync(host, _HostWithJobSource + _Job("Close", "shop.close"));

        // then
        (await _FailAsync(host)).Should().Contain("+ Shop.Host: job \"shop.close\": Close");
    }

    [Theory]
    [InlineData("<ProduceReferenceAssembly>false</ProduceReferenceAssembly>")]
    [InlineData("<CopyBuildOutputToOutputDirectory>false</CopyBuildOutputToOutputDirectory>")]
    public async Task should_check_a_host_for_which_the_build_writes_no_reference_assembly(string properties)
    {
        var host = await _WriteHostWithJobAsync(properties);
        await _PassAsync(host, _Update);
        await _PassAsync(host);
        await _WriteSourceAsync(host, _HostWithJobSource + _Job("Close", "shop.close"));

        var output = await _FailAsync(host);

        output.Should().Contain("+ Shop.Host: job \"shop.close\": Close");
    }

    // A trimmed or native publish needs packs that this feed without a network does not have. Both run the same step.
    [Fact]
    public async Task should_check_the_map_in_a_publish_and_name_the_command_for_its_configuration()
    {
        // given a host that declares one more module in the configuration that a publish has
        var host = await _WriteHostAsync("Shop Host", await _WriteOrdersAsync());
        await _WriteSourceAsync(host, _HostSource + _ExtraModule("!DEBUG"));
        await _PassAsync(host, _Update);

        // when
        var (exitCode, output) = await _RunAsync("publish", host, []);

        // then
        exitCode.Should().NotBe(0, output);
        output
            .Should()
            .Contain("+ Shop Host: adds module: Extra")
            .And.Contain($"dotnet build \"{host}\" -c Release -p:UpdateAppMap=true");

        // when the developer runs it, then the map stays out of what is published
        await _PassAsync(host, "-c", "Release", _Update);
        (exitCode, output) = await _RunAsync("publish", host, []);
        exitCode.Should().Be(0, output);
        Directory.EnumerateFiles(_InFolderOf(host, "bin/Release/net11.0/publish"), "*AppMap*").Should().BeEmpty();
    }

    [Fact]
    public async Task should_compare_one_map_with_every_framework_of_a_host()
    {
        // given a host that adds one more module on one of its frameworks
        var orders = await _WriteOrdersAsync();
        var host = await _WriteHostAsync(
            "Shop Host",
            orders,
            """
            <TargetFramework /><TargetFrameworks>net11.0;net11.0-windows</TargetFrameworks>
            <EnableWindowsTargeting>true</EnableWindowsTargeting>
            <DisableTransitiveFrameworkReferenceDownloads>true</DisableTransitiveFrameworkReferenceDownloads>
            <DefineConstants Condition="'$(Extra)' == '$(TargetFramework)'">$(DefineConstants);EXTRA</DefineConstants>
            <HeadlessAppMapPath Condition="'$(Own)' == '$(TargetFramework)'">AppMap.own.txt</HeadlessAppMapPath>
            """
        );
        await _WriteSourceAsync(host, _HostSource + _ExtraModule("EXTRA"));

        // when both write it at once, then both accept it
        await _PassAsync(host, _Update);
        await _PassAsync(host);

        // when one of them declares something else
        var output = await _FailAsync(host, "-p:Extra=net11.0-windows");

        // then
        output
            .Should()
            .Contain("the projects it references declare for net11.0-windows.")
            .And.Contain("+ Shop Host: adds module: Extra")
            .And.Contain("set HeadlessAppMapPath in the project file")
            .And.NotContain("declare for net11.0.");

        // when that framework has its own file, then each keeps to its own
        string[] own = ["-p:Extra=net11.0-windows", "-p:Own=net11.0-windows"];
        await _PassAsync(host, [.. own, _Update]);
        await _PassAsync(host, own);
        (await File.ReadAllTextAsync(_InFolderOf(host, "AppMap.own.txt"), AbortToken)).Should().Contain("Extra");
        (await File.ReadAllTextAsync(_InFolderOf(host, "AppMap.txt"), AbortToken)).Should().NotContain("Extra");
    }

    [Fact]
    public async Task should_keep_the_maps_of_two_hosts_apart_in_one_build()
    {
        // given
        var orders = await _WriteOrdersAsync();
        var api = await _WriteHostAsync("Shop Api", orders);
        var worker = await _WriteHostAsync("Shop Worker", orders);
        var solution = Path.Combine(Path.GetDirectoryName(api)!, "Shop.slnx");
        await File.WriteAllTextAsync(
            solution,
            $"""<Solution><Project Path="{api}" /><Project Path="{worker}" /><Project Path="{orders}" /></Solution>""",
            AbortToken
        );

        // when
        await _PassAsync(solution, "-m", _Update);
        await _PassAsync(solution, "-m");

        // then the library, which the same update reached, has none
        (await File.ReadAllTextAsync(_InFolderOf(api, "AppMap.txt"), AbortToken))
            .Should()
            .Contain("\nShop Api\n")
            .And.NotContain("Shop Worker");
        (await File.ReadAllTextAsync(_InFolderOf(worker, "AppMap.txt"), AbortToken))
            .Should()
            .Contain("\nShop Worker\n");
        File.Exists(_InFolderOf(orders, "AppMap.txt")).Should().BeFalse();
    }

    [Theory]
    [InlineData("<OutputType>Library</OutputType>")]
    [InlineData("<IsTestProject>true</IsTestProject>")]
    [InlineData("<IsTestingPlatformApplication>true</IsTestingPlatformApplication>")]
    public async Task should_ask_to_delete_a_map_that_nothing_keeps_up_to_date(string properties)
    {
        var project = await _WriteHostAsync("Shop Tests", await _WriteOrdersAsync(), properties);
        await _WriteSourceAsync(project, "public static class Program { public static void Main() { } }");
        await File.WriteAllTextAsync(_InFolderOf(project, "AppMap.txt"), "", AbortToken);

        var output = await _FailAsync(project);

        output.Should().Contain("Shop Tests.csproj is no host").And.Contain("Delete the file.");
    }

    private async Task<string> _WriteHostWithJobAsync(string properties = "")
    {
        var host = await _WriteHostAsync("Shop.Host", await _WriteOrdersAsync(), properties);
        await _WriteSourceAsync(host, _HostWithJobSource);

        return host;
    }

    private Task<string> _WriteOrdersAsync() =>
        feed.WriteProjectAsync("Orders", ["Headless.Jobs.Abstractions"], _OrdersSource, AbortToken);

    private Task<string> _WriteHostAsync(string name, string orders, string properties = "", string source = "") =>
        feed.WriteProjectAsync(
            name,
            ["Headless.Jobs.Abstractions"],
            source + _HostSource,
            AbortToken,
            $"""<ProjectReference Include="{orders}" />""",
            "<OutputType>Exe</OutputType>" + properties
        );

    private Task _WriteSourceAsync(string project, string source) =>
        File.WriteAllTextAsync(_InFolderOf(project, "Source.cs"), source, AbortToken);

    private static string _InFolderOf(string project, string file) =>
        Path.Combine(Path.GetDirectoryName(project)!, file);

    private async Task _PassAsync(string project, params string[] options)
    {
        var (exitCode, output) = await _BuildAsync(project, options);

        exitCode.Should().Be(0, output);
    }

    private async Task<string> _FailAsync(string project, params string[] options)
    {
        var (exitCode, output) = await _BuildAsync(project, options);

        exitCode.Should().NotBe(0, output);

        return output;
    }

    private Task<(int ExitCode, string Output)> _BuildAsync(string project, string[] options) =>
        _RunAsync("build", project, options);

    private async Task<(int ExitCode, string Output)> _RunAsync(string verb, string project, string[] options)
    {
        var run = await AnalyzerDeliveryTests.RunDotNetAsync([verb, project, "-nologo", .. options], AbortToken);

        return (run.ExitCode, run.Output.ToString());
    }

    private static string _ExtraModule(string condition) => $$"""

        #if {{condition}}
        services.AddModule<Extra>();

        public sealed partial class Extra : IModule;
        #endif
        """;

    private static string _Job(string name, string identity) => $$"""

        [Headless.Jobs.Job("{{identity}}")]
        public sealed class {{name}} : Headless.Jobs.IJob
        {
            public System.Threading.Tasks.ValueTask<Headless.Primitives.Result> ExecuteAsync(
                Headless.Jobs.JobContext context,
                System.Threading.CancellationToken cancellationToken
            ) => new(Headless.Primitives.Result.Success);
        }
        """;
}
