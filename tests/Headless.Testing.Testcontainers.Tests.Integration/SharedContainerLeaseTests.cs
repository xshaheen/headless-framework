// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Docker.DotNet.Models;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Testcontainers.RabbitMq;

namespace Tests;

/// <summary>
/// A process that uses a shared container holds a lease on it, so a host cleanup can tell a container a run still uses
/// from an idle one. The resource reaper removes each lease after this test process ends.
/// </summary>
[Collection<RabbitMqCustomImageFixture>]
public sealed class SharedContainerLeaseTests(RabbitMqCustomImageFixture fixture) : TestBase
{
    [Fact]
    public async Task should_hold_one_lease_per_process_that_the_resource_reaper_owns()
    {
        var name = $"headless-testing-lease-selftest-{Guid.NewGuid():N}";

        await SharedTestContainers.LeaseAsync(name, AbortToken);
        await SharedTestContainers.LeaseAsync(name, AbortToken);

        var leases = await _LeasesOfAsync(name);

        var lease = leases.Should().ContainSingle().Subject;
        lease
            .Labels.Should()
            .Contain(ResourceReaper.ResourceReaperSessionLabel, ResourceReaper.DefaultSessionId.ToString("D"));
        lease
            .Labels.Should()
            .Contain(SharedTestContainers.LeasePidLabel, Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task should_lease_the_shared_container_before_a_test_uses_it()
    {
        if (!SharedTestContainers.IsEnabled)
        {
            return;
        }

        var name = SharedTestContainers.ContainerName(
            "rabbitmq",
            RabbitMqCustomImageFixture.CustomImage,
            RabbitMqBuilder.DefaultUsername
        );

        fixture.Container.Name.TrimStart('/').Should().Be(name);
        (await _LeasesOfAsync(name)).Should().ContainSingle();

        var root = Environment.GetEnvironmentVariable("HEADLESS_TESTCONTAINERS_LEASE_DIR");
        if (!string.IsNullOrWhiteSpace(root))
        {
            var directory = Path.Combine(root, name);
            File.Exists(Path.Combine(directory, "gate")).Should().BeTrue();
            Directory.Exists(Path.Combine(directory, ResourceReaper.DefaultSessionId.ToString("N"))).Should().BeTrue();
        }
    }

    private static async Task<IReadOnlyList<VolumeResponse>> _LeasesOfAsync(string name)
    {
        var endpoint =
            TestcontainersSettings.OS.DockerEndpointAuthConfig
            ?? throw new InvalidOperationException("No Docker endpoint was found.");
        using var client = endpoint.GetDockerClientBuilder().Build();

        var response = await client.Volumes.ListAsync(
            new VolumesListParameters
            {
                Filters = new Dictionary<string, IDictionary<string, bool>>(StringComparer.Ordinal)
                {
                    ["label"] = new Dictionary<string, bool>(StringComparer.Ordinal)
                    {
                        [$"{SharedTestContainers.LeaseLabel}={name}"] = true,
                    },
                },
            },
            AbortToken
        );

        // This process's leases only: another run may lease the same shared container at the same time.
        return
        [
            .. response.Volumes.Where(static volume =>
                volume.Labels.TryGetValue(ResourceReaper.ResourceReaperSessionLabel, out var session)
                && string.Equals(session, ResourceReaper.DefaultSessionId.ToString("D"), StringComparison.Ordinal)
            ),
        ];
    }
}
