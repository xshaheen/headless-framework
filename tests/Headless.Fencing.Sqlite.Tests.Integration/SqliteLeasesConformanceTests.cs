// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;

namespace Tests;

// Omitted scenario: should_skip_a_lease_another_unit_claimed_when_claiming_inside_a_unit keeps two claiming units
// open at once, which SQLite's single write transaction per database file cannot do; the second unit's begin waits for
// the first unit to end.
[Collection<SqliteFencingFixture>]
public sealed class SqliteLeasesConformanceTests(SqliteFencingFixture fixture)
    : RelationalLeasesConformanceTests<SqliteFencingFixture>(fixture)
{
    /// <summary>
    /// The shared scenario holds both sweepers inside a handler at once, each with a claimed lease in its open unit,
    /// which SQLite's single write transaction per file cannot do: the second sweeper's unit waits for the first's.
    /// The sweepers still race here, and every lease must still reach exactly one committed handler.
    /// </summary>
    [Fact]
    public override async Task should_hand_each_expired_lease_to_exactly_one_committed_handler_when_sweepers_race()
    {
        var kind = CreateKind();
        await using var hostA = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        await using var hostB = await Fixture.CreateHostAsync(cancellationToken: AbortToken);
        var generations = await SeedExpiredAsync(hostA, kind, 10);
        var invocations = new ConcurrentBag<string>();

        var results = await Task.WhenAll(
            new[] { hostA, hostB }.Select(host =>
                Task.Run(
                    async () =>
                        await host.Leases.SweepExpiredAsync(
                            kind,
                            async (lease, unit, ct) =>
                            {
                                invocations.Add(lease.Resource);
                                await Fixture.WriteHandoffAsync(unit, lease, ct);
                            },
                            limit: 100,
                            AbortToken
                        ),
                    AbortToken
                )
            )
        );

        results.Should().AllSatisfy(r => r.Failures.Should().BeEmpty());
        var handled = results.SelectMany(static r => r.Handled).ToList();

        handled.Should().OnlyHaveUniqueItems(static l => l.Resource);
        handled.Select(static l => l.Resource).Should().BeEquivalentTo(generations.Keys);
        handled.Should().AllSatisfy(l => l.Generation.Should().Be(generations[l.Resource]));
        invocations.Should().OnlyHaveUniqueItems().And.HaveCount(10);

        var handoffs = await Fixture.ReadHandoffsAsync(kind, AbortToken);
        handoffs.Should().BeEquivalentTo(generations.Select(static p => new LeaseHandoff("", p.Key, p.Value)));

        foreach (var resource in generations.Keys)
        {
            (await Fixture.ReadLeaseAsync(HostKey(kind, resource), AbortToken))!
                .State.Should()
                .Be(StoredLeaseState.Abandoned);
        }
    }

    [Fact]
    public override Task should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease()
    {
        return base.should_read_the_status_without_waiting_on_an_uncommitted_write_to_the_lease();
    }
}
