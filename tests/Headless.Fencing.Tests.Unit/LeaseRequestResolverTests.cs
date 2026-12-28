// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Fencing;
using Headless.Testing.Tests;

namespace Tests;

public sealed class LeaseRequestResolverTests : TestBase
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" job")]
    [InlineData("job ")]
    public void should_reject_a_blank_or_padded_kind(string kind)
    {
        var resolver = new FencingTestContext().Resolver;

        var act = () => resolver.Resolve(kind, "order-1");

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" order-1")]
    [InlineData("order-1 ")]
    [InlineData("order-1\t")]
    public void should_reject_a_blank_or_padded_resource(string resource)
    {
        var resolver = new FencingTestContext().Resolver;

        var act = () => resolver.Resolve("job", resource);

        act.Should().Throw<ArgumentException>();
    }

    // PostgreSQL cannot store NUL; an unpaired surrogate is not Unicode, so Npgsql's UTF-8 encoder refuses it and
    // SqlClient sends it as U+FFFD, merging distinct keys. Found by the differential oracle (seeds 1, 12, and 20).
    // The values are built in code: attribute arguments are stored as UTF-8, which would turn a lone surrogate into
    // U+FFFD before the test ever ran.
    private static readonly string[] _Unportable =
    [
        "x\u0000y",
        "lone\ud800",
        "\udc00lone",
        "\udc00\ud800",
        "t\u0000",
        "t\ud800",
    ];

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    [InlineData(2, 4)]
    [InlineData(2, 5)]
    public void should_reject_a_key_part_no_provider_stores_unchanged(int part, int valueIndex)
    {
        var value = _Unportable[valueIndex];
        var context = new FencingTestContext();

        if (part == 2)
        {
            context.Tenant.Id = value;
        }

        var act = () => context.Resolver.Resolve(part == 0 ? value : "job", part == 1 ? value : "order-1");
        var actLease = () =>
            LeaseRequestResolver.ResolveLease(
                new FencedLease(part == 2 ? value : null, part == 0 ? value : "job", part == 1 ? value : "order-1", 1)
            );

        act.Should().Throw<ArgumentException>();
        actLease.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("Job")]
    [InlineData("caf\u00e9")]
    [InlineData("cafe\u0301")]
    [InlineData("stra\u00dfe")]
    [InlineData("a b")]
    [InlineData("r\u200b")]
    [InlineData("x\u0001y")]
    [InlineData("\ud83d\ude00")]
    public void should_keep_a_key_part_every_provider_stores_unchanged(string value)
    {
        var context = new FencingTestContext();
        context.Tenant.Id = value;

        var key = context.Resolver.Resolve(value, value);

        key.Should().Be(new LeaseKey(value, value, value));
    }

    [Fact]
    public void should_reject_a_null_kind_or_resource()
    {
        var resolver = new FencingTestContext().Resolver;

        resolver.Invoking(r => r.Resolve(null!, "order-1")).Should().Throw<ArgumentNullException>();
        resolver.Invoking(r => r.Resolve("job", null!)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_accept_a_kind_and_resource_exactly_at_their_limits()
    {
        // given
        var resolver = new FencingTestContext().Resolver;
        var kind = new string('k', FencingFieldLimits.KindMaxLength);
        var resource = new string('r', FencingFieldLimits.ResourceMaxLength);

        // when
        var key = resolver.Resolve(kind, resource);

        // then
        key.Should().Be(new LeaseKey("", kind, resource));
    }

    [Fact]
    public void should_reject_a_kind_one_unit_over_its_limit()
    {
        var resolver = new FencingTestContext().Resolver;
        var kind = new string('k', FencingFieldLimits.KindMaxLength + 1);

        var act = () => resolver.Resolve(kind, "order-1");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_a_resource_one_unit_over_its_limit()
    {
        var resolver = new FencingTestContext().Resolver;
        var resource = new string('r', FencingFieldLimits.ResourceMaxLength + 1);

        var act = () => resolver.Resolve("job", resource);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_map_a_null_tenant_to_the_host_scope()
    {
        var context = new FencingTestContext();
        context.Tenant.Id = null;

        var key = context.Resolver.Resolve("job", "order-1");

        key.Should().Be(new LeaseKey("", "job", "order-1"));
        key.PublicTenantId.Should().BeNull();
    }

    [Fact]
    public void should_read_the_current_tenant_on_every_call()
    {
        // given
        var context = new FencingTestContext();

        // when
        LeaseKey first;
        LeaseKey second;

        using (context.Tenant.Change("t1"))
        {
            first = context.Resolver.Resolve("job", "order-1");
        }

        using (context.Tenant.Change("t2"))
        {
            second = context.Resolver.Resolve("job", "order-1");
        }

        var host = context.Resolver.Resolve("job", "order-1");

        // then
        first.TenantId.Should().Be("t1");
        second.TenantId.Should().Be("t2");
        host.TenantId.Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" t1")]
    [InlineData("t1 ")]
    public void should_reject_a_blank_or_padded_current_tenant(string tenantId)
    {
        var context = new FencingTestContext();
        context.Tenant.Id = tenantId;

        var act = () => context.Resolver.Resolve("job", "order-1");

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_accept_a_tenant_at_its_limit_and_reject_one_over()
    {
        var context = new FencingTestContext();

        context.Tenant.Id = new string('t', FencingFieldLimits.TenantIdMaxLength);
        context.Resolver.Resolve("job", "order-1").TenantId.Should().HaveLength(FencingFieldLimits.TenantIdMaxLength);

        context.Tenant.Id = new string('t', FencingFieldLimits.TenantIdMaxLength + 1);
        context.Resolver.Invoking(r => r.Resolve("job", "order-1")).Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_key_a_lease_by_its_own_tenant_not_the_current_one()
    {
        // given — a lease handed to another context keeps the identity it was granted under
        var context = new FencingTestContext();
        context.Tenant.Id = "t2";

        // when
        var key = LeaseRequestResolver.ResolveLease(new FencedLease("t1", "job", "order-1", 7));
        var hostKey = LeaseRequestResolver.ResolveLease(new FencedLease(null, "job", "order-1", 7));

        // then
        key.Should().Be(new LeaseKey("t1", "job", "order-1"));
        hostKey.Should().Be(new LeaseKey("", "job", "order-1"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_reject_a_lease_whose_generation_is_not_positive(long generation)
    {
        var act = () => LeaseRequestResolver.ResolveLease(new FencedLease(null, "job", "order-1", generation));

        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData(null, " job", "order-1")]
    [InlineData(null, "job", "order-1 ")]
    [InlineData("", "job", "order-1")]
    [InlineData(" t1", "job", "order-1")]
    public void should_reject_a_lease_with_an_invalid_identity(string? tenantId, string kind, string resource)
    {
        var act = () => LeaseRequestResolver.ResolveLease(new FencedLease(tenantId, kind, resource, 1));

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_reject_a_null_lease()
    {
        var act = () => LeaseRequestResolver.ResolveLease(null!);

        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void should_accept_durations_at_both_bounds()
    {
        var context = new FencingTestContext();

        context.Resolver.ValidateDuration(context.Options.MinimumLeaseDuration).Should().Be(TimeSpan.FromSeconds(1));
        context.Resolver.ValidateDuration(context.Options.MaximumLeaseDuration).Should().Be(TimeSpan.FromDays(1));
    }

    [Fact]
    public void should_truncate_a_duration_to_whole_microseconds()
    {
        // PostgreSQL stores microseconds and truncates a finer interval silently, while SQL Server and the in-memory
        // store keep 100-nanosecond ticks; the differential oracle measured the drift as 1 to 9 ticks per grant.
        var context = new FencingTestContext();

        context
            .Resolver.ValidateDuration(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(15))
            .Should()
            .Be(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(10));
        context
            .Resolver.ValidateDuration(TimeSpan.FromMinutes(2) + TimeSpan.FromTicks(9))
            .Should()
            .Be(TimeSpan.FromMinutes(2));
    }

    [Fact]
    public void should_reject_durations_outside_the_bounds()
    {
        var context = new FencingTestContext();

        var tooShort = () => context.Resolver.ValidateDuration(TimeSpan.FromMilliseconds(999));
        var tooLong = () => context.Resolver.ValidateDuration(TimeSpan.FromDays(1) + TimeSpan.FromTicks(1));
        var zero = () => context.Resolver.ValidateDuration(TimeSpan.Zero);

        tooShort.Should().Throw<ArgumentOutOfRangeException>();
        tooLong.Should().Throw<ArgumentOutOfRangeException>();
        zero.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_read_the_duration_bounds_on_every_call()
    {
        var context = new FencingTestContext();
        context.Options.MaximumLeaseDuration = TimeSpan.FromMinutes(1);

        var act = () => context.Resolver.ValidateDuration(TimeSpan.FromMinutes(2));

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void should_reject_a_duration_that_truncates_below_the_minimum_or_to_zero()
    {
        var context = new FencingTestContext();
        context.Options.MinimumLeaseDuration = TimeSpan.FromTicks(1);

        var truncatesToZero = () => context.Resolver.ValidateDuration(TimeSpan.FromTicks(5));
        truncatesToZero.Should().Throw<ArgumentOutOfRangeException>();

        context.Options.MinimumLeaseDuration = TimeSpan.FromTicks(15);

        var truncatesBelowMinimum = () => context.Resolver.ValidateDuration(TimeSpan.FromTicks(15));
        truncatesBelowMinimum.Should().Throw<ArgumentOutOfRangeException>();

        context.Resolver.ValidateDuration(TimeSpan.FromTicks(20)).Should().Be(TimeSpan.FromTicks(20));
    }

    [Fact]
    public void should_reject_a_duration_past_the_portable_limit_even_when_options_exceed_it()
    {
        var context = new FencingTestContext();
        context.Options.MaximumLeaseDuration = TimeSpan.MaxValue;

        var overLimit = () => context.Resolver.ValidateDuration(TimeSpan.FromDays(3_000_000));
        var max = () => context.Resolver.ValidateDuration(TimeSpan.MaxValue);

        overLimit.Should().Throw<ArgumentOutOfRangeException>();
        max.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" job")]
    public void should_reject_an_invalid_kind_for_maintenance_calls(string kind)
    {
        var act = () => LeaseRequestResolver.ResolveKind(kind);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_accept_no_progress_and_progress_exactly_at_its_limits()
    {
        var atLimit = new LeaseProgress(
            new byte[FencingFieldLimits.ProgressMaxBytes],
            new string('c', FencingFieldLimits.ProgressContractMaxLength)
        );

        LeaseRequestResolver.ValidateProgress(null).Should().BeNull();
        LeaseRequestResolver.ValidateProgress(atLimit).Should().BeSameAs(atLimit);
    }

    [Fact]
    public void should_reject_a_progress_payload_over_the_limit()
    {
        var progress = new LeaseProgress(new byte[FencingFieldLimits.ProgressMaxBytes + 1], "exports.cursor/v1");

        var act = () => LeaseRequestResolver.ValidateProgress(progress);

        act.Should().Throw<ArgumentException>().WithParameterName("progress").WithMessage("*65536*");
    }

    [Fact]
    public void should_reject_a_progress_contract_over_the_limit()
    {
        var progress = new LeaseProgress([1], new string('c', FencingFieldLimits.ProgressContractMaxLength + 1));

        var act = () => LeaseRequestResolver.ValidateProgress(progress);

        act.Should().Throw<ArgumentException>().WithParameterName("progress");
    }

    [Fact]
    public void should_reject_a_progress_contract_no_provider_stores_unchanged()
    {
        string[] invalid = ["cursor\0v1", "cursor\ud800v1", " cursor", "cursor "];

        foreach (var contract in invalid)
        {
            var progress = new LeaseProgress([1], contract);

            var act = () => LeaseRequestResolver.ValidateProgress(progress);

            act.Should().Throw<ArgumentException>().WithParameterName("progress");
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_refuse_a_blank_progress_contract(string contract)
    {
        var act = () => new LeaseProgress([1], contract);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_copy_the_progress_payload()
    {
        byte[] payload = [1, 2, 3];

        var progress = new LeaseProgress(payload, "exports.cursor/v1");
        payload[0] = 9;

        progress.Payload.ToArray().Should().Equal(1, 2, 3);
        progress.Contract.Should().Be("exports.cursor/v1");
    }

    [Fact]
    public void should_hold_a_holder_to_the_limit_the_caller_passes()
    {
        var atLimit = new LeaseGrantOptions { Holder = new string('h', 405) };
        var overLimit = new LeaseGrantOptions { Holder = new string('h', 406) };

        LeaseRequestResolver.ValidateGrantOptions(atLimit, 405).Should().BeSameAs(atLimit);
        LeaseRequestResolver.ValidateGrantOptions(new LeaseGrantOptions(), 1).Holder.Should().BeNull();
        var act = () => LeaseRequestResolver.ValidateGrantOptions(overLimit, 405);

        act.Should().Throw<ArgumentException>().WithParameterName("options");
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("node\0a")]
    [InlineData(" node-a")]
    public void should_refuse_a_holder_no_provider_stores_unchanged_under_a_caller_limit(string holder)
    {
        var act = () => LeaseRequestResolver.ValidateGrantOptions(new LeaseGrantOptions { Holder = holder }, 405);

        act.Should().Throw<ArgumentException>().WithParameterName("options");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void should_refuse_a_holder_limit_that_is_not_positive(int holderMaxLength)
    {
        var act = () => LeaseRequestResolver.ValidateGrantOptions(new LeaseGrantOptions(), holderMaxLength);

        act.Should().Throw<ArgumentOutOfRangeException>().WithParameterName(nameof(holderMaxLength));
    }

    [Fact]
    public void should_refuse_an_undefined_takeover_under_a_caller_limit()
    {
        var act = () =>
            LeaseRequestResolver.ValidateGrantOptions(new LeaseGrantOptions { Takeover = (LeaseTakeover)99 }, 405);

        act.Should().Throw<InvalidEnumArgumentException>();
    }
}
