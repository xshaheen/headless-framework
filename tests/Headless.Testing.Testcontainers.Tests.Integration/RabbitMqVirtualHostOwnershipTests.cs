// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using RabbitMQ.Client;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class RabbitMqOwnershipFixture : HeadlessRabbitMqFixture, ICollectionFixture<RabbitMqOwnershipFixture>
{
    // These tests sweep the broker and leave virtual hosts without a connection. On a shared broker, that sweep reaches
    // other runs' virtual hosts, and a virtual host stamped in the future outlives a killed run.
    protected override bool ShareContainer => false;
}

[Collection<RabbitMqOwnershipFixture>]
public sealed class RabbitMqVirtualHostOwnershipTests(RabbitMqOwnershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_connect_to_a_virtual_host_of_the_fixtures_own()
    {
        var factory = new ConnectionFactory { Uri = new Uri(fixture.ConnectionString) };
        await using var connection = await factory.CreateConnectionAsync(AbortToken);

        factory.VirtualHost.Should().Be(fixture.VirtualHost);
        fixture.VirtualHost.Should().MatchRegex("^hf_[0-9a-f]{12}$");
    }

    [Fact]
    public async Task should_delete_the_virtual_host_on_dispose()
    {
        var other = await _CreateOwnershipAsync();

        await other.DisposeAsync();

        (await _VirtualHostsAsync()).Should().NotContain(other.VirtualHost).And.Contain(fixture.VirtualHost);
    }

    [Fact]
    public async Task should_succeed_when_disposed_twice()
    {
        var other = await _CreateOwnershipAsync();

        await other.DisposeAsync();
        await other.DisposeAsync();

        (await _VirtualHostsAsync()).Should().NotContain(other.VirtualHost).And.Contain(fixture.VirtualHost);
    }

    [Fact]
    public async Task should_fail_dispose_within_its_bound_when_the_delete_never_returns()
    {
        var stalled = StalledExecContainer.Create(fixture.Container, "delete_vhost");
        // The bound also covers the real rabbitmqctl commands CreateAsync runs first (add_vhost, set_permissions),
        // which take over 2 s while other container suites load the machine. Each attempt gets an equal share of the
        // bound, so 20 s keeps the setup clear of it and still ends the stalled delete inside the 30 s ceiling below.
        var other = await RabbitMqVirtualHostOwnership.CreateAsync(
            stalled,
            (ushort)fixture.Port,
            fixture.UserName,
            fixture.Password,
            AbortToken,
            commandTimeout: TimeSpan.FromSeconds(20)
        );

        var dispose = other.DisposeAsync().AsTask();
        // real-wait: the delete bound is a real-time I/O timeout; a dispose that never returns fails here, not the run.
        var finished = await Task.WhenAny(dispose, Task.Delay(TimeSpan.FromSeconds(30), AbortToken));

        finished.Should().BeSameAs(dispose, "a delete that never returns must not hold the fixture's disposal");
        (await dispose.Awaiting(task => task).Should().ThrowAsync<TimeoutException>()).WithMessage(
            $"*delete_vhost {other.VirtualHost}*"
        );
        (await _ConnectionVirtualHostsAsync())
            .Should()
            .NotContain(other.VirtualHost, "the lease closes even when the delete fails");

        await _RabbitMqCtlAsync("delete_vhost", other.VirtualHost);
    }

    [Fact]
    public async Task should_fail_create_within_its_bound_when_a_command_never_returns()
    {
        var stalled = StalledExecContainer.Create(fixture.Container, "list_vhosts");
        var create = RabbitMqVirtualHostOwnership.CreateAsync(
            stalled,
            (ushort)fixture.Port,
            fixture.UserName,
            fixture.Password,
            AbortToken,
            commandTimeout: TimeSpan.FromSeconds(2)
        );

        // real-wait: the command bound is a real-time I/O timeout; a start that never returns fails here, not the run.
        var finished = await Task.WhenAny(create, Task.Delay(TimeSpan.FromSeconds(30), AbortToken));

        finished.Should().BeSameAs(create, "a command that never returns must not hold the fixture's start");
        (await create.Awaiting(task => task).Should().ThrowAsync<TimeoutException>()).WithMessage("*list_vhosts*");
    }

    [Fact]
    public async Task should_close_the_lease_and_keep_the_virtual_host_on_release()
    {
        var other = await _CreateOwnershipAsync();

        await other.ReleaseLeaseAsync();

        (await _VirtualHostsAsync()).Should().Contain(other.VirtualHost, "the container's removal deletes it instead");
        (await _ConnectionVirtualHostsAsync()).Should().NotContain(other.VirtualHost);

        await _RabbitMqCtlAsync("delete_vhost", other.VirtualHost);
    }

    [Fact]
    public async Task should_sweep_an_unused_virtual_host_once_it_is_past_its_creation_grace()
    {
        // A virtual host with the owner naming and no connection is what a killed run leaves behind; one created just
        // now may belong to an owner that has not connected yet.
        var orphan = TestDatabaseOwner.NewId();
        var fresh = TestDatabaseOwner.NewId();
        await _RabbitMqCtlAsync("add_vhost", orphan, "--description", "0");
        // 2100-01-01T00:00:00Z: created after any sweep, so always inside the grace.
        await _RabbitMqCtlAsync("add_vhost", fresh, "--description", "4102444800");

        var next = await _CreateOwnershipAsync();
        await next.DisposeAsync();

        var virtualHosts = await _VirtualHostsAsync();
        virtualHosts.Should().NotContain(orphan);
        virtualHosts.Should().Contain(fresh, "a virtual host inside its creation grace may still get its owner");
        virtualHosts
            .Should()
            .Contain(fixture.VirtualHost, "a live owner keeps its virtual host through another's sweep");

        await _RabbitMqCtlAsync("delete_vhost", fresh);
    }

    [Fact]
    public async Task should_continue_sweeping_and_creating_virtual_host_when_one_dead_vhost_delete_stalls()
    {
        var stuckOrphan = TestDatabaseOwner.NewId();
        var droppableOrphan = TestDatabaseOwner.NewId();
        await _RabbitMqCtlAsync("add_vhost", stuckOrphan, "--description", "0");
        await _RabbitMqCtlAsync("add_vhost", droppableOrphan, "--description", "0");

        var stalled = StalledExecContainer.Create(fixture.Container, stuckOrphan);

        try
        {
            var next = await RabbitMqVirtualHostOwnership.CreateAsync(
                stalled,
                (ushort)fixture.Port,
                fixture.UserName,
                fixture.Password,
                AbortToken,
                commandTimeout: TimeSpan.FromSeconds(4)
            );
            var created = next.VirtualHost;

            try
            {
                var virtualHosts = await _VirtualHostsAsync();
                virtualHosts.Should().Contain(created);
                virtualHosts.Should().NotContain(droppableOrphan);
                virtualHosts.Should().Contain(stuckOrphan);
            }
            finally
            {
                await next.DisposeAsync();
            }
        }
        finally
        {
            await _RabbitMqCtlAsync("delete_vhost", stuckOrphan);
            var remaining = await _VirtualHostsAsync();
            if (remaining.Contains(droppableOrphan))
            {
                await _RabbitMqCtlAsync("delete_vhost", droppableOrphan);
            }
        }
    }

    private Task<RabbitMqVirtualHostOwnership> _CreateOwnershipAsync()
    {
        return RabbitMqVirtualHostOwnership.CreateAsync(
            fixture.Container,
            (ushort)fixture.Port,
            fixture.UserName,
            fixture.Password,
            AbortToken
        );
    }

    private async Task<List<string>> _VirtualHostsAsync()
    {
        var output = await _RabbitMqCtlAsync("list_vhosts", "-q", "--no-table-headers", "name");

        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    // Closing the lease waits for the broker's close-ok, so the broker has dropped it from this list by then.
    private async Task<List<string>> _ConnectionVirtualHostsAsync()
    {
        var output = await _RabbitMqCtlAsync("list_connections", "-q", "--no-table-headers", "vhost");

        return [.. output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
    }

    private async Task<string> _RabbitMqCtlAsync(params string[] arguments)
    {
        var result = await RabbitMqCtl.ExecAsync(fixture.Container, arguments, AbortToken);
        result.ExitCode.Should().Be(0, result.Stderr);

        return result.Stdout;
    }
}
