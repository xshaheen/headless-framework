// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

public sealed class UnitOfWorkTransactionLocksTests : TestBase
{
    private static readonly LockKey<int> _Wallet = new("wallet");
    private static readonly LockKey _Seed = new("seed");

    private readonly IUnitOfWorkTransactionLocks _feature = Substitute.For<IUnitOfWorkTransactionLocks>();
    private readonly IUnitOfWork _unit = Substitute.For<IUnitOfWork>();

    public UnitOfWorkTransactionLocksTests()
    {
        _unit.GetFeature<IUnitOfWorkTransactionLocks>().Returns(_feature);
        _unit
            .GetOrAdd(
                Arg.Any<IUnitOfWorkTransactionLocks>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkTransactionLocks, UnitOfWorkTransactionLocks>>()
            )
            .Returns(call =>
                call.Arg<Func<IUnitOfWork, IUnitOfWorkTransactionLocks, UnitOfWorkTransactionLocks>>()(_unit, _feature)
            );
    }

    [Fact]
    public void should_name_the_capable_providers_when_no_feature_is_registered()
    {
        // given
        var unit = Substitute.For<IUnitOfWork>();
        unit.GetFeature<IUnitOfWorkTransactionLocks>().Returns((IUnitOfWorkTransactionLocks?)null);

        // when
        var act = () => unit.TransactionLocks;

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage(
                "*AddHeadlessPostgreSqlTransactionLocks*AddHeadlessSqlServerTransactionLocks*UsePostgreSql*UseSqlServer*"
            );
    }

    [Fact]
    public async Task should_forward_the_bound_unit_and_a_single_resource_request_with_its_mode()
    {
        // given
        _Grant(true);
        var timeout = TimeSpan.FromSeconds(3);

        // when
        var exclusive = await _unit.TransactionLocks.TryAcquireAsync("orders:1", timeout, AbortToken);
        var shared = await _unit.TransactionLocks.TryAcquireSharedAsync("journal:acme", timeout, AbortToken);

        // then — the binding forwards the handle it was created for, the mode, and the caller's wait unchanged
        exclusive.Should().Be(new TransactionLockHandle("orders:1"));
        shared.Should().Be(new TransactionLockHandle("journal:acme"));
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Is<IReadOnlyList<DistributedReadWriteLockRequest>>(r =>
                    r.SequenceEqual(
                        new[] { new DistributedReadWriteLockRequest("orders:1", DistributedLockMode.Write) }
                    )
                ),
                timeout,
                AbortToken
            );
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Is<IReadOnlyList<DistributedReadWriteLockRequest>>(r =>
                    r.SequenceEqual(
                        new[] { new DistributedReadWriteLockRequest("journal:acme", DistributedLockMode.Read) }
                    )
                ),
                timeout,
                AbortToken
            );
    }

    [Fact]
    public async Task should_forward_the_resource_a_typed_key_names_through_every_member()
    {
        // given
        _Grant(true);
        var locks = _unit.TransactionLocks;

        // when
        TransactionLockHandle?[] keyed =
        [
            await locks.AcquireAsync(_Wallet, 7, cancellationToken: AbortToken),
            await locks.TryAcquireAsync(_Wallet, 7, cancellationToken: AbortToken),
            await locks.AcquireSharedAsync(_Wallet, 7, cancellationToken: AbortToken),
            await locks.TryAcquireSharedAsync(_Wallet, 7, cancellationToken: AbortToken),
        ];
        TransactionLockHandle?[] keyless =
        [
            await locks.AcquireAsync(_Seed, cancellationToken: AbortToken),
            await locks.TryAcquireAsync(_Seed, cancellationToken: AbortToken),
            await locks.AcquireSharedAsync(_Seed, cancellationToken: AbortToken),
            await locks.TryAcquireSharedAsync(_Seed, cancellationToken: AbortToken),
        ];

        // then
        keyed.Should().OnlyContain(handle => handle == new TransactionLockHandle("wallet:7"));
        keyless.Should().OnlyContain(handle => handle == new TransactionLockHandle("seed"));
    }

    [Fact]
    public async Task should_canonicalize_uniform_sets_into_distinct_ordinal_order()
    {
        // given
        _Grant(true);

        // when
        var exclusive = await _unit.TransactionLocks.AcquireAllAsync(
            ["wallet:b", "Wallet:a", "wallet:a", "wallet:b"],
            cancellationToken: AbortToken
        );
        var shared = await _unit.TransactionLocks.AcquireAllSharedAsync(
            ["journal:b", "Journal:a", "journal:a", "journal:b"],
            cancellationToken: AbortToken
        );

        // then — ordinal: upper case sorts first, and case is identity, not a duplicate
        DistributedReadWriteLockRequest[] expectedExclusive =
        [
            new("Wallet:a", DistributedLockMode.Write),
            new("wallet:a", DistributedLockMode.Write),
            new("wallet:b", DistributedLockMode.Write),
        ];
        DistributedReadWriteLockRequest[] expectedShared =
        [
            new("Journal:a", DistributedLockMode.Read),
            new("journal:a", DistributedLockMode.Read),
            new("journal:b", DistributedLockMode.Read),
        ];

        exclusive.Select(h => h.Resource).Should().Equal("Wallet:a", "wallet:a", "wallet:b");
        shared.Select(h => h.Resource).Should().Equal("Journal:a", "journal:a", "journal:b");
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Is<IReadOnlyList<DistributedReadWriteLockRequest>>(r => r.SequenceEqual(expectedExclusive)),
                Arg.Any<TimeSpan>(),
                AbortToken
            );
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Is<IReadOnlyList<DistributedReadWriteLockRequest>>(r => r.SequenceEqual(expectedShared)),
                Arg.Any<TimeSpan>(),
                AbortToken
            );
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_canonicalize_mixed_sets_ordinally_with_exclusive_winning_over_shared(bool writeFirst)
    {
        // given
        _Grant(true);
        DistributedReadWriteLockRequest[] requests = writeFirst
            ?
            [
                new("wallet:42", DistributedLockMode.Write),
                new("journal:acme", DistributedLockMode.Write),
                new("journal:acme", DistributedLockMode.Read),
                new("Journal:acme", DistributedLockMode.Read),
            ]
            :
            [
                new("wallet:42", DistributedLockMode.Write),
                new("journal:acme", DistributedLockMode.Read),
                new("journal:acme", DistributedLockMode.Write),
                new("Journal:acme", DistributedLockMode.Read),
            ];

        // when
        var handles = await _unit.TransactionLocks.AcquireAllAsync(requests, cancellationToken: AbortToken);

        // then
        DistributedReadWriteLockRequest[] expected =
        [
            new("Journal:acme", DistributedLockMode.Read),
            new("journal:acme", DistributedLockMode.Write),
            new("wallet:42", DistributedLockMode.Write),
        ];
        handles.Select(h => h.Resource).Should().Equal("Journal:acme", "journal:acme", "wallet:42");
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Is<IReadOnlyList<DistributedReadWriteLockRequest>>(r => r.SequenceEqual(expected)),
                Arg.Any<TimeSpan>(),
                AbortToken
            );
    }

    [Fact]
    public async Task should_default_acquire_to_thirty_seconds_and_try_to_one_attempt()
    {
        // given
        _Grant(true);
        _feature
            .TryAcquire(_unit, Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(), Arg.Any<TimeSpan>())
            .Returns(true);
        var locks = _unit.TransactionLocks;
        DistributedReadWriteLockRequest[] mixed =
        [
            new("a", DistributedLockMode.Read),
            new("b", DistributedLockMode.Write),
        ];

        // when
        await locks.AcquireAsync("a", cancellationToken: AbortToken);
        await locks.AcquireSharedAsync("a", cancellationToken: AbortToken);
        await locks.AcquireAllAsync(["a", "b"], cancellationToken: AbortToken);
        await locks.AcquireAllSharedAsync(["a", "b"], cancellationToken: AbortToken);
        await locks.AcquireAllAsync(mixed, cancellationToken: AbortToken);
        locks.Acquire("a");
        locks.AcquireShared("a");
        locks.AcquireAll(["a", "b"]);
        locks.AcquireAllShared(["a", "b"]);
        locks.AcquireAll(mixed);

        await locks.TryAcquireAsync("a", cancellationToken: AbortToken);
        await locks.TryAcquireSharedAsync("a", cancellationToken: AbortToken);
        await locks.TryAcquireAllAsync(["a", "b"], cancellationToken: AbortToken);
        await locks.TryAcquireAllSharedAsync(["a", "b"], cancellationToken: AbortToken);
        await locks.TryAcquireAllAsync(mixed, cancellationToken: AbortToken);
        locks.TryAcquire("a");
        locks.TryAcquireShared("a");
        locks.TryAcquireAll(["a", "b"]);
        locks.TryAcquireAllShared(["a", "b"]);
        locks.TryAcquireAll(mixed);

        // then
        var thirtySeconds = TimeSpan.FromSeconds(30);
        await _feature
            .Received(5)
            .TryAcquireAsync(
                _unit,
                Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(),
                thirtySeconds,
                AbortToken
            );
        await _feature
            .Received(5)
            .TryAcquireAsync(
                _unit,
                Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(),
                TimeSpan.Zero,
                AbortToken
            );
        _feature
            .Received(5)
            .TryAcquire(_unit, Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(), thirtySeconds);
        _feature
            .Received(5)
            .TryAcquire(_unit, Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(), TimeSpan.Zero);
    }

    [Fact]
    public async Task should_return_null_from_try_forms_when_the_provider_reports_contention()
    {
        // given
        _Grant(false);
        _feature
            .TryAcquire(_unit, Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(), Arg.Any<TimeSpan>())
            .Returns(false);
        var locks = _unit.TransactionLocks;
        DistributedReadWriteLockRequest[] mixed =
        [
            new("a", DistributedLockMode.Read),
            new("b", DistributedLockMode.Write),
        ];

        // when / then
        (await locks.TryAcquireAsync("a", TimeSpan.FromMilliseconds(500), AbortToken)).Should().BeNull();
        (await locks.TryAcquireSharedAsync("a", TimeSpan.FromMilliseconds(500), AbortToken)).Should().BeNull();
        (await locks.TryAcquireAllAsync(["a", "b"], TimeSpan.FromMilliseconds(500), AbortToken)).Should().BeNull();
        (await locks.TryAcquireAllSharedAsync(["a", "b"], TimeSpan.FromMilliseconds(500), AbortToken))
            .Should()
            .BeNull();
        (await locks.TryAcquireAllAsync(mixed, TimeSpan.FromMilliseconds(500), AbortToken)).Should().BeNull();
        locks.TryAcquire("a", TimeSpan.FromMilliseconds(500)).Should().BeNull();
        locks.TryAcquireShared("a", TimeSpan.FromMilliseconds(500)).Should().BeNull();
        locks.TryAcquireAll(["a", "b"], TimeSpan.FromMilliseconds(500)).Should().BeNull();
        locks.TryAcquireAllShared(["a", "b"], TimeSpan.FromMilliseconds(500)).Should().BeNull();
        locks.TryAcquireAll(mixed, TimeSpan.FromMilliseconds(500)).Should().BeNull();
    }

    [Fact]
    public async Task should_throw_a_timeout_naming_the_single_resource_or_the_joined_set()
    {
        // given
        _Grant(false);
        _feature
            .TryAcquire(_unit, Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(), Arg.Any<TimeSpan>())
            .Returns(false);
        var locks = _unit.TransactionLocks;

        // when
        var single = async () => await locks.AcquireAsync("a", TimeSpan.FromSeconds(5), AbortToken);
        var singleShared = async () => await locks.AcquireSharedAsync("a", TimeSpan.FromSeconds(5), AbortToken);
        var set = async () => await locks.AcquireAllAsync(["b", "a"], TimeSpan.FromSeconds(5), AbortToken);
        var sharedSet = async () => await locks.AcquireAllSharedAsync(["b", "a"], TimeSpan.FromSeconds(5), AbortToken);
        var mixedSet = async () =>
            await locks.AcquireAllAsync(
                [
                    new DistributedReadWriteLockRequest("b", DistributedLockMode.Write),
                    new DistributedReadWriteLockRequest("a", DistributedLockMode.Read),
                ],
                TimeSpan.FromSeconds(5),
                AbortToken
            );
        var syncSet = () => locks.AcquireAll(["b", "a"], TimeSpan.Zero);

        // then
        (await single.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which.Resource.Should().Be("a");
        (await singleShared.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which.Resource.Should().Be("a");
        (await set.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which.Resource.Should().Be("a+b");
        (await sharedSet.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which.Resource.Should().Be("r:a+r:b");
        (await mixedSet.Should().ThrowAsync<LockAcquisitionTimeoutException>()).Which.Resource.Should().Be("r:a+w:b");
        syncSet
            .Should()
            .Throw<LockAcquisitionTimeoutException>()
            .Where(e => e.Resource == "a+b" && e.Message.Contains("first attempt", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(-2)]
    [InlineData(-1000)]
    public async Task should_reject_a_negative_wait_before_calling_the_provider(int milliseconds)
    {
        // given
        var locks = _unit.TransactionLocks;
        var timeout = TimeSpan.FromMilliseconds(milliseconds);

        // when
        var act = async () => await locks.AcquireAsync("a", timeout, AbortToken);

        // then
        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_an_infinite_wait_through_unchanged()
    {
        // given
        _Grant(true);

        // when
        await _unit.TransactionLocks.AcquireAsync("a", Timeout.InfiniteTimeSpan, AbortToken);

        // then
        await _feature
            .Received(1)
            .TryAcquireAsync(
                _unit,
                Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(),
                Timeout.InfiniteTimeSpan,
                AbortToken
            );
    }

    [Fact]
    public void should_reject_an_empty_set_or_a_blank_name_before_calling_the_provider()
    {
        // given
        var locks = _unit.TransactionLocks;

        // when
        var empty = () => locks.TryAcquireAll(Array.Empty<string>());
        var blank = () => locks.TryAcquireAll(["a", " "]);
        var nullName = () => locks.TryAcquireAll(["a", null!]);
        var nullSet = () => locks.TryAcquireAll((IEnumerable<string>)null!);

        var emptyRequests = () => locks.TryAcquireAll(Array.Empty<DistributedReadWriteLockRequest>());
        var nullRequests = () => locks.TryAcquireAll((IEnumerable<DistributedReadWriteLockRequest>)null!);
        var nullEntry = () =>
            locks.TryAcquireAll([new DistributedReadWriteLockRequest("a", DistributedLockMode.Read), null!]);
        var blankRequestResource = () =>
            locks.TryAcquireAll([new DistributedReadWriteLockRequest(" ", DistributedLockMode.Read)]);
        var noneMode = () => locks.TryAcquireAll([new DistributedReadWriteLockRequest("a", DistributedLockMode.None)]);
        var undefinedMode = () =>
            locks.TryAcquireAll([new DistributedReadWriteLockRequest("a", (DistributedLockMode)99)]);

        // then
        empty.Should().Throw<ArgumentException>();
        blank.Should().Throw<ArgumentException>();
        nullName.Should().Throw<ArgumentNullException>();
        nullSet.Should().Throw<ArgumentNullException>();

        emptyRequests.Should().Throw<ArgumentException>();
        nullRequests.Should().Throw<ArgumentNullException>();
        nullEntry.Should().Throw<ArgumentNullException>();
        blankRequestResource.Should().Throw<ArgumentException>();
        noneMode.Should().Throw<ArgumentException>();
        undefinedMode.Should().Throw<ArgumentException>();
        _feature.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public void should_compare_handles_by_resource()
    {
        new TransactionLockHandle("orders:1").Should().Be(new TransactionLockHandle("orders:1"));
        new TransactionLockHandle("orders:1").Should().NotBe(new TransactionLockHandle("orders:2"));
    }

    [Theory]
    [InlineData("orders:1 ")]
    [InlineData(" orders:1")]
    [InlineData("orders\01")]
    public void should_reject_non_portable_resource_names_before_calling_the_provider(string resource)
    {
        _AssertNonPortableRejected(resource);
    }

    [Fact]
    public void should_reject_unpaired_surrogate_resource_names_before_calling_the_provider()
    {
        // Built at runtime because IL string attributes normalize lone UTF-16 surrogates to U+FFFD.
        _AssertNonPortableRejected("orders:" + '\uD800');
    }

    private void _AssertNonPortableRejected(string resource)
    {
        // given
        var locks = _unit.TransactionLocks;

        // when
        var single = () => locks.TryAcquire(resource);
        var uniform = () => locks.TryAcquireAll([resource]);
        var mixed = () =>
            locks.TryAcquireAll([new DistributedReadWriteLockRequest(resource, DistributedLockMode.Read)]);

        // then
        single.Should().Throw<ArgumentException>();
        uniform.Should().Throw<ArgumentException>();
        mixed.Should().Throw<ArgumentException>();
        _feature.ReceivedCalls().Should().BeEmpty();
    }

    private void _Grant(bool acquired)
    {
        _feature
            .TryAcquireAsync(
                _unit,
                Arg.Any<IReadOnlyList<DistributedReadWriteLockRequest>>(),
                Arg.Any<TimeSpan>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.FromResult(acquired));
    }
}
