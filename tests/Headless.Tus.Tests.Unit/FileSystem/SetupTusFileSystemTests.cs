// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using tusdotnet.Interfaces;

namespace Tests.FileSystem;

public sealed class SetupTusFileSystemTests : TestBase
{
    private static readonly string _Root = Path.Combine(Path.GetTempPath(), "headless-tus-setup-never-created");

    public static TheoryData<string> Overloads => ["configuration", "action", "action-with-provider"];

    private static void _Register(IServiceCollection services, string overload)
    {
        services.AddHeadlessTus(tus =>
        {
            switch (overload)
            {
                case "configuration":
                    tus.UseFileSystem(
                        new ConfigurationBuilder()
                            .AddInMemoryCollection(
                                new Dictionary<string, string?>(StringComparer.Ordinal)
                                {
                                    ["BaseDirectoryPath"] = _Root,
                                    ["MinimumFreeBytes"] = "1024",
                                }
                            )
                            .Build()
                    );
                    break;
                case "action":
                    tus.UseFileSystem(options =>
                    {
                        options.BaseDirectoryPath = _Root;
                        options.MinimumFreeBytes = 1024;
                    });
                    break;
                default:
                    tus.UseFileSystem(
                        (options, _) =>
                        {
                            options.BaseDirectoryPath = _Root;
                            options.MinimumFreeBytes = 1024;
                        }
                    );
                    break;
            }
        });
    }

    [Theory]
    [MemberData(nameof(Overloads))]
    public void should_resolve_store_and_host_store_as_one_singleton(string overload)
    {
        // given
        var services = new ServiceCollection();
        _Register(services, overload);
        using var provider = services.BuildServiceProvider();

        // when
        var store = provider.GetRequiredService<TusFileSystemStore>();

        // then
        provider.GetRequiredService<TusFileSystemStore>().Should().BeSameAs(store);
        provider.GetRequiredService<ITusStore>().Should().BeSameAs(store);
        var options = provider.GetRequiredService<IOptions<TusFileSystemStoreOptions>>().Value;
        options.BaseDirectoryPath.Should().Be(_Root);
        options.MinimumFreeBytes.Should().Be(1024);
    }

    [Fact]
    public void should_register_the_folder_as_a_provisioned_resource_and_create_nothing_on_resolution()
    {
        // given
        var services = new ServiceCollection();
        _Register(services, "action");
        using var provider = services.BuildServiceProvider();

        // when
        provider.GetRequiredService<TusFileSystemStore>();
        var provisioners = provider.GetServices<IResourceProvisioner>().ToList();

        // then - creating the folder is the deploy step's job
        Directory.Exists(_Root).Should().BeFalse();
        provisioners.Should().ContainSingle();
        // The value is what an operator passes to 'resources provision -k', so the constant must not change it.
        provisioners[0].Kind.Should().Be(SetupTusFileSystem.DirectoryResourceKind).And.Be("TusDirectory");
        provisioners[0].Name.Should().Be(_Root);
        provisioners[0].StartupCheck.Should().Be(ResourceStartupCheck.GateReadiness);
    }

    [Fact]
    public void should_register_http_context_accessor()
    {
        // given
        var services = new ServiceCollection();
        _Register(services, "action");
        using var provider = services.BuildServiceProvider();

        // when, then - it carries a creating request's free-space reservation to the store
        provider.GetService<IHttpContextAccessor>().Should().NotBeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData("relative/uploads")]
    public void should_fail_resolution_for_a_folder_that_is_not_an_absolute_path(string path)
    {
        // given
        var services = new ServiceCollection();
        services.AddHeadlessTus(tus => tus.UseFileSystem(options => options.BaseDirectoryPath = path));
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetRequiredService<TusFileSystemStore>();

        // then
        act.Should().Throw<OptionsValidationException>();
    }
}
