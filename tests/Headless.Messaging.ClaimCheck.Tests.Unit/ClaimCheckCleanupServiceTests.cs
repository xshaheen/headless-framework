// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Coordination;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Testing.Tests;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// The cleanup pass on a fake clock: which blobs it deletes, which it keeps, when it runs, and that one failed pass does
/// not stop the next.
/// </summary>
public sealed class ClaimCheckCleanupServiceTests : TestBase
{
    private static readonly DateTimeOffset _Unknown = DateTimeOffset.MinValue;

    private readonly ClaimCheckTestKit _kit = new();

    public ClaimCheckCleanupServiceTests()
    {
        _kit.Options.Retention = TimeSpan.FromDays(7);
    }

    [Fact]
    public async Task should_delete_only_the_body_older_than_the_retention_and_keep_one_of_unknown_age()
    {
        // given: bodies aged 6 days, 8 days, and one whose store reports no time at all
        var now = _kit.Clock.GetUtcNow();
        var young = _Seed("orders.created", now.AddDays(-6));
        var old = _Seed("orders.created", now.AddDays(-8));
        var unknown = _Seed("orders.created", _Unknown, _Unknown);

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        sweep.Deleted.Should().Be(1);
        _kit.Storage.Keys.Select(static key => key.Path).Should().BeEquivalentTo([young, unknown]);
        _kit.Storage.Keys.Select(static key => key.Path).Should().NotContain(old);
    }

    [Fact]
    public async Task should_age_a_body_by_its_last_write_when_the_store_reports_no_creation_time()
    {
        // given
        var now = _kit.Clock.GetUtcNow();
        _Seed("orders.created", _Unknown, now.AddDays(-8));

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        sweep.Deleted.Should().Be(1);
        _kit.Storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_old_blobs_outside_the_claim_layout()
    {
        // given: other data in the same container, and a malformed key under the prefix, all long expired
        var old = _kit.Clock.GetUtcNow().AddDays(-30);
        _kit.Storage.Seed(ClaimCheckTestKit.Container, "invoices/2025/january.pdf", old, old);
        _kit.Storage.Seed(ClaimCheckTestKit.Container, "headless-claim-check/orders.created/not-an-id", old, old);

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        sweep.Deleted.Should().Be(0);
        _kit.Storage.Keys.Should().HaveCount(2);
    }

    [Fact]
    public async Task should_delete_expired_bodies_on_every_page_of_the_listing()
    {
        // given: more expired bodies than one listing page holds
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        for (var i = 0; i < 1_201; i++)
        {
            _Seed("orders.created", old);
        }

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        sweep.Deleted.Should().Be(1_201);
        _kit.Storage.Keys.Should().BeEmpty();
        _kit.Storage.ListCalls.Should().BeGreaterThan(1);
    }

    [Fact]
    public async Task should_list_nothing_on_a_host_that_does_not_hold_the_duty()
    {
        // given
        _Seed("orders.created", _kit.Clock.GetUtcNow().AddDays(-8));
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(false);

        // when
        using var service = _Service();
        await service.RunPassAsync(duty, AbortToken);

        // then
        _kit.Storage.ListCalls.Should().Be(0);
        _kit.Storage.Keys.Should().ContainSingle();
        duty.DidNotReceive().RecordProgress();
    }

    [Fact]
    public async Task should_record_no_progress_on_a_failed_pass_and_delete_on_the_next()
    {
        // given: the first listing fails
        _Seed("orders.created", _kit.Clock.GetUtcNow().AddDays(-8));
        _kit.Storage.ListFault = static call => call == 1 ? new TimeoutException("The store timed out.") : null;
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(true);
        using var service = _Service();

        // when
        await service.RunPassAsync(duty, AbortToken);

        // then
        duty.DidNotReceive().RecordProgress();
        _kit.Storage.Keys.Should().ContainSingle();

        // when
        await service.RunPassAsync(duty, AbortToken);

        // then
        duty.Received(1).RecordProgress();
        _kit.Storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_count_the_deletes_the_store_refused_and_keep_those_bodies()
    {
        // given: two expired bodies, one of which the store refuses to delete
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        var refused = _Seed("orders.created", old);
        _Seed("orders.created", old);
        var failure = new IOException("Access denied.");
        _kit.Storage.DeleteFault = path => string.Equals(path, refused, StringComparison.Ordinal) ? failure : null;

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        sweep.Should().Be(new ClaimCheckSweep(Deleted: 1, Failed: 1, FirstFailure: failure));
        _kit.Storage.Keys.Select(static key => key.Path).Should().ContainSingle().Which.Should().Be(refused);
    }

    [Fact]
    public async Task should_record_no_progress_when_the_store_refused_every_delete()
    {
        // given
        _Seed("orders.created", _kit.Clock.GetUtcNow().AddDays(-8));
        _kit.Storage.DeleteFault = static _ => new IOException("Access denied.");
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(true);
        using var service = _Service();

        // when
        await service.RunPassAsync(duty, AbortToken);

        // then
        duty.DidNotReceive().RecordProgress();
        _kit.Storage.Keys.Should().ContainSingle();
    }

    [Fact]
    public async Task should_record_progress_when_some_deletes_succeeded()
    {
        // given
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        var refused = _Seed("orders.created", old);
        _Seed("orders.created", old);
        _kit.Storage.DeleteFault = path =>
            string.Equals(path, refused, StringComparison.Ordinal) ? new IOException("Access denied.") : null;
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(true);
        using var service = _Service();

        // when
        await service.RunPassAsync(duty, AbortToken);

        // then
        duty.Received(1).RecordProgress();
        _kit.Storage.Keys.Should().ContainSingle();
    }

    [Fact]
    public async Task should_delete_once_an_interval_has_passed_and_not_at_start()
    {
        // given
        _Seed("orders.created", _kit.Clock.GetUtcNow().AddDays(-8));
        using var service = _Service();

        // when: the host starts, and its loop waits on the interval timer
        await service.StartAsync(AbortToken);
        await _kit.Clock.WhenTimerCreated(_kit.Options.Cleanup.Interval).WaitAsync(AbortToken);

        // then: nothing ran at start
        _kit.Storage.ListCalls.Should().Be(0);

        // when: one interval passes
        var deletedOnce = _kit.Storage.WhenBulkDeletedAsync();
        _kit.Clock.Advance(_kit.Options.Cleanup.Interval);
        await deletedOnce.WaitAsync(AbortToken);

        // then
        await service.StopAsync(AbortToken);
        _kit.Storage.Keys.Should().BeEmpty();
    }

    [Fact]
    public async Task should_never_list_when_cleanup_is_disabled()
    {
        // given
        _Seed("orders.created", _kit.Clock.GetUtcNow().AddDays(-8));
        _kit.Options.Cleanup.Enabled = false;
        using var service = _Service();

        // when: several intervals pass
        await service.StartAsync(AbortToken);
        await service.ExecuteTask!;
        _kit.Clock.Advance(_kit.Options.Cleanup.Interval * 5);
        await service.StopAsync(AbortToken);

        // then
        _kit.Storage.ListCalls.Should().Be(0);
        _kit.Storage.Keys.Should().ContainSingle();
    }

    [Fact]
    public async Task should_bound_pages_listed_per_sweep_pass()
    {
        // given: more expired pages than the default 20-page pass cap
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        for (var i = 0; i < 10_500; i++)
        {
            _Seed("orders.created", old);
        }

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then
        _kit.Storage.ListCalls.Should().Be(20);
        sweep.Deleted.Should().Be(10_000);
        _kit.Storage.Keys.Should().HaveCount(500);
    }

    [Fact]
    public async Task should_trip_circuit_breaker_after_consecutive_all_failed_delete_pages()
    {
        // given: 8 pages of expired bodies and a store refusing every delete
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        for (var i = 0; i < 4_000; i++)
        {
            _Seed("orders.created", old);
        }

        _kit.Storage.DeleteFault = static _ => new IOException("Throttled.");

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then: stops after 5 consecutive all-failed pages instead of hammering the store across all 8
        _kit.Storage.ListCalls.Should().Be(5);
        sweep.Deleted.Should().Be(0);
        sweep.Failed.Should().Be(2_500);
        sweep.FirstFailure.Should().BeOfType<IOException>();
    }

    [Fact]
    public async Task should_stop_sweep_when_max_run_duration_budget_is_exhausted()
    {
        // given: 3 pages of expired bodies and the clock advances past MaxRunDuration during page 1
        var old = _kit.Clock.GetUtcNow().AddDays(-8);
        for (var i = 0; i < 1_500; i++)
        {
            _Seed("orders.created", old);
        }

        _kit.Options.Cleanup.MaxRunDuration = TimeSpan.FromSeconds(10);
        var advanced = false;
        _kit.Storage.DeleteFault = _ =>
        {
            if (!advanced)
            {
                advanced = true;
                _kit.Clock.Advance(TimeSpan.FromSeconds(10));
            }

            return null;
        };

        // when
        using var sweeper = _Service();
        var sweep = await sweeper.SweepAsync(AbortToken);

        // then: finishes the first page and yields before listing a second page
        _kit.Storage.ListCalls.Should().Be(1);
        sweep.Deleted.Should().Be(500);
        _kit.Storage.Keys.Should().HaveCount(1_000);
    }

    [Fact]
    public async Task should_resume_listing_cursor_across_passes_so_leading_unexpired_pages_do_not_starve_later_expired_blobs()
    {
        // given: an alphabetically earlier type fills 2 pages of unexpired blobs before a later type's expired blobs
        var fresh = _kit.Clock.GetUtcNow();
        var old = fresh.AddDays(-8);
        for (var i = 0; i < 1_000; i++)
        {
            _Seed("aaa.unexpired", fresh);
        }

        for (var i = 0; i < 10; i++)
        {
            _Seed("zzz.expired", old);
        }

        _kit.Options.Cleanup.MaxBatchesPerRun = 1;
        using var sweeper = _Service();

        // when: pass 1 and pass 2 scan the leading unexpired pages, and pass 3 reaches the later expired page
        var pass1 = await sweeper.SweepAsync(AbortToken);
        var pass2 = await sweeper.SweepAsync(AbortToken);
        var pass3 = await sweeper.SweepAsync(AbortToken);

        // then: cursor advances across passes instead of rescanning page 1 forever
        pass1.Deleted.Should().Be(0);
        pass2.Deleted.Should().Be(0);
        pass3.Deleted.Should().Be(10);
        _kit.Storage.Keys.Should().HaveCount(1_000);
    }

    [Fact]
    public async Task should_reset_listing_cursor_when_duty_ownership_is_lost()
    {
        // given: 2 pages, pass 1 scans page 1 and holds a continuation token
        var fresh = _kit.Clock.GetUtcNow();
        var old = fresh.AddDays(-8);
        for (var i = 0; i < 500; i++)
        {
            _Seed("aaa.first", fresh);
        }

        for (var i = 0; i < 5; i++)
        {
            _Seed("zzz.second", old);
        }

        _kit.Options.Cleanup.MaxBatchesPerRun = 1;
        var shouldRun = true;
        var duty = Substitute.For<IClusterDuty>();
        duty.ShouldRun().Returns(_ => shouldRun);
        using var sweeper = _Service();

        // when: pass 1 stops at page 1, ownership is lost on pass 2, then regained on pass 3
        await sweeper.RunPassAsync(duty, AbortToken);
        shouldRun = false;
        await sweeper.RunPassAsync(duty, AbortToken);
        shouldRun = true;
        await sweeper.RunPassAsync(duty, AbortToken);

        // then: pass 3 restarted at page 1 (500 unexpired blobs) rather than resuming the pre-loss cursor
        _kit.Storage.Keys.Should().HaveCount(505);
    }

    private ClaimCheckCleanupService _Service() =>
        new(
            _kit.ClaimCheck(),
            Options.Create(_kit.Options),
            _kit.Clock,
            NullLogger<ClaimCheckCleanupService>.Instance,
            new LocalClusterDutyElection()
        );

    private string _Seed(string messageName, DateTimeOffset created, DateTimeOffset? modified = null)
    {
        var path = ClaimCheckBlobPath.NewPath(messageName, Guid.CreateVersion7(_kit.Clock.GetUtcNow()));
        _kit.Storage.Seed(ClaimCheckTestKit.Container, path, created, modified ?? created);
        return path;
    }
}
