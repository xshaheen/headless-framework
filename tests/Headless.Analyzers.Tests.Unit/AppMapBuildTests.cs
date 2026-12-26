// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

/// <summary>
/// Proves what a developer sees of the app map, in hosts that restore the packages. Every path holds a space.
/// </summary>
[Collection<PackageFeedCollection>]
public sealed class AppMapBuildTests(AnalyzerDeliveryTests.PackageFeed feed) : TestBase
{
    private const string _Update = "-p:UpdateAppMap=true";

    private static readonly string _OrdersSource =
        "namespace Orders;\ninternal static class Hidden;\n" + _Job("Sweep", "orders.sweep");

    private const string _HostSource = """
        using Headless.Hosting;

        Microsoft.Extensions.DependencyInjection.IServiceCollection services = null!;
        services.AddModule<Orders.AppModule>();
        """;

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
            """
        );
        await _WriteSourceAsync(
            host,
            $$"""
            {{_HostSource}}
            #if EXTRA
            services.AddModule<Extra>();

            public sealed class Extra : IModule
            {
                public static void Register(Microsoft.Extensions.DependencyInjection.IServiceCollection services) { }
            }
            #endif
            """
        );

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
            .And.NotContain("declare for net11.0.");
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

    private async Task<(int ExitCode, string Output)> _BuildAsync(string project, string[] options)
    {
        var build = await AnalyzerDeliveryTests.RunDotNetAsync(["build", project, "-nologo", .. options], AbortToken);

        return (build.ExitCode, build.Output.ToString());
    }

    private static string _Job(string name, string identity) => $$"""

        [Headless.Jobs.Job("{{identity}}")]
        public sealed class {{name}} : Headless.Jobs.IJob
        {
            public System.Threading.Tasks.ValueTask ExecuteAsync(
                Headless.Jobs.JobContext context,
                System.Threading.CancellationToken cancellationToken
            ) => default;
        }
        """;
}
