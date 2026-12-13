// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace Tests;

public sealed class WireContractAssemblyDiscoveryTests : TestBase
{
    [Fact]
    public void should_partition_deps_json_into_projects_headless_packages_and_exclude_third_party_packages()
    {
        const string depsJson = """
            {
              "runtimeTarget": {
                "name": ".NETCoreApp,Version=v10.0",
                "signature": ""
              },
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "MyApp.Api/1.0.0": {
                    "dependencies": {
                      "MyApp.Domain": "1.0.0",
                      "Headless.Api": "0.58.0",
                      "Acme.Shared.Errors": "1.2.0",
                      "Npgsql": "10.0.4",
                      "SomeAnalyzer": "1.0.0"
                    },
                    "runtime": {
                      "MyApp.Api.dll": {}
                    }
                  },
                  "MyApp.Domain/1.0.0": {
                    "runtime": {
                      "MyApp.Domain.dll": {}
                    }
                  },
                  "Headless.Api/0.58.0": {
                    "dependencies": {
                      "Headless.Primitives": "0.58.0"
                    },
                    "runtime": {
                      "lib/net10.0/Headless.Api.dll": {}
                    }
                  },
                  "Headless.Primitives/0.58.0": {
                    "runtime": {
                      "lib/net10.0/Headless.Primitives.dll": {}
                    }
                  },
                  "Acme.Shared.Errors/1.2.0": {
                    "dependencies": {
                      "Headless.Primitives": "0.58.0"
                    },
                    "runtime": {
                      "lib/net10.0/Acme.Shared.Errors.dll": {}
                    }
                  },
                  "Npgsql/10.0.4": {
                    "runtime": {
                      "lib/net10.0/Npgsql.dll": {}
                    }
                  },
                  "SomeAnalyzer/1.0.0": {
                    "dependencies": {
                      "Headless.Primitives": "0.58.0"
                    }
                  }
                }
              },
              "libraries": {
                "MyApp.Api/1.0.0": { "type": "project" },
                "MyApp.Domain/1.0.0": { "type": "project" },
                "Headless.Api/0.58.0": { "type": "package" },
                "Headless.Primitives/0.58.0": { "type": "package" },
                "Acme.Shared.Errors/1.2.0": { "type": "package" },
                "Npgsql/10.0.4": { "type": "package" },
                "SomeAnalyzer/1.0.0": { "type": "package" }
              }
            }
            """;

        var path = _WriteTempFile(depsJson);

        try
        {
            var ok = WireContractAssemblyDiscovery.TryReadDepsFile(path, out var projects, out var headlessPackages);

            ok.Should().BeTrue();
            projects.Should().BeEquivalentTo(["MyApp.Api", "MyApp.Domain"]);
            headlessPackages
                .Should()
                .BeEquivalentTo(["Headless.Api", "Headless.Primitives", "Acme.Shared.Errors"])
                .And.NotContain("Npgsql")
                .And.NotContain("SomeAnalyzer");
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void should_handle_cyclic_dependencies_and_missing_runtime_target_in_deps_json()
    {
        const string depsJson = """
            {
              "targets": {
                ".NETCoreApp,Version=v10.0": {
                  "CycleA/1.0.0": {
                    "dependencies": { "CycleB": "1.0.0" },
                    "runtime": { "lib/net10.0/CycleA.dll": {} }
                  },
                  "CycleB/1.0.0": {
                    "dependencies": { "CycleA": "1.0.0" },
                    "runtime": { "lib/net10.0/CycleB.dll": {} }
                  }
                }
              },
              "libraries": {
                "CycleA/1.0.0": { "type": "package" },
                "CycleB/1.0.0": { "type": "package" }
              }
            }
            """;

        var path = _WriteTempFile(depsJson);

        try
        {
            var ok = WireContractAssemblyDiscovery.TryReadDepsFile(path, out var projects, out var headlessPackages);

            ok.Should().BeTrue();
            projects.Should().BeEmpty();
            headlessPackages.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("{ not valid json")]
    [InlineData("""{ "targets": {} }""")]
    [InlineData("""{ "targets": {}, "libraries": {} }""")]
    public void should_return_false_when_deps_json_is_malformed_or_incomplete(string content)
    {
        var path = _WriteTempFile(content);

        try
        {
            var ok = WireContractAssemblyDiscovery.TryReadDepsFile(path, out var projects, out var headlessPackages);

            ok.Should().BeFalse();
            projects.Should().BeEmpty();
            headlessPackages.Should().BeEmpty();
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void should_return_false_when_deps_json_file_does_not_exist()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.deps.json");

        var ok = WireContractAssemblyDiscovery.TryReadDepsFile(missing, out var projects, out var headlessPackages);

        ok.Should().BeFalse();
        projects.Should().BeEmpty();
        headlessPackages.Should().BeEmpty();
    }

    [Fact]
    public void should_fall_back_to_referenced_assemblies_when_application_has_no_deps_file()
    {
        var environment = Substitute.For<IHostEnvironment>();
        // Headless.OpenApi is a library assembly without its own .deps.json beside it in this test output.
        environment.ApplicationName.Returns(typeof(HeadlessOpenApiOptions).Assembly.GetName().Name);

        var partManager = new ApplicationPartManager();
        partManager.ApplicationParts.Add(new AssemblyPart(typeof(WireContractAssemblyDiscoveryTests).Assembly));

        var services = new ServiceCollection();
        services.AddSingleton(environment);
        services.AddSingleton(partManager);
        using var provider = services.BuildServiceProvider();

        var (catalogAssemblies, errorCodeClassAssemblies) = WireContractAssemblyDiscovery.Discover(provider, [], []);

        catalogAssemblies.Should().Contain(typeof(Headless.Primitives.ApiResultErrorCodes).Assembly);
        errorCodeClassAssemblies.Should().Contain(typeof(WireContractAssemblyDiscoveryTests).Assembly);
    }

    private static string _WriteTempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"headless-deps-{Guid.NewGuid():N}.deps.json");
        File.WriteAllText(path, content);
        return path;
    }
}
