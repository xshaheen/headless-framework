// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.DistributedLocks;
using Headless.Primitives;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using NSubstitute.Extensions;

#pragma warning disable HF3006 // The constructor and the key it forms are what these tests prove, so each test shows its own declaration.
namespace Tests;

/// <summary>Key formation is shared with <c>CacheEntry</c>, whose tests cover each key type and the escaping.</summary>
public sealed class LockKeyTests : TestBase
{
    private static readonly LockKey<Guid> _Wallet = new("wallet");
    private static readonly LockKey _Seed = new("seed");

    [Fact]
    public void should_join_the_name_a_colon_and_the_key()
    {
        var id = Guid.Parse("8F14E45F-CEEA-467A-9575-3A3A0C1B0F2B");

        _Wallet.GetResource(id).Should().Be("wallet:8f14e45f-ceea-467a-9575-3a3a0c1b0f2b");
        new LockKey<int>("wallet").GetResource(-42).Should().Be("wallet:-42");
        new LockKey<UserId>("user").GetResource(new UserId("u-1")).Should().Be("user:u-1");
        new LockKey<(int Year, int Month)>("period", key => $"{key.Year}-{key.Month}")
            .GetResource((2026, 3))
            .Should()
            .Be("period:2026-3");
        _Seed.Name.Should().Be("seed");
    }

    [Fact]
    public void should_never_form_one_resource_from_two_different_keys()
    {
        new LockKey<string>("a").GetResource("b:c").Should().NotBe(new LockKey<string>("a:b").GetResource("c"));

#pragma warning disable HF3005 // The declaration the constructor refuses is what this test proves.
        FluentActions.Invoking(() => new LockKey("a:b")).Should().Throw<ArgumentException>();
#pragma warning restore HF3005
    }

    [Fact]
    public async Task should_run_the_work_under_the_resource_the_key_names()
    {
        // given
        var id = Guid.NewGuid();
        var resources = new List<string>();
        var provider = Substitute.For<IDistributedLock>();
        provider
            .TryAcquireAsync(Arg.Do<string>(resources.Add), Arg.Any<DistributedLockAcquireOptions?>(), AbortToken)
            .Returns(_ => Task.FromResult<IDistributedLease?>(Substitute.For<IDistributedLease>()));
        var runs = 0;

        // when
        await provider.TryUsingAsync(_Wallet, id, () => _Run(), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Wallet, id, _ => _Run(), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Wallet, id, 2, state => _Run(state), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Wallet, id, 2, (state, _) => _Run(state), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Seed, () => _Run(), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Seed, _ => _Run(), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Seed, 2, state => _Run(state), cancellationToken: AbortToken);
        await provider.TryUsingAsync(_Seed, 2, (state, _) => _Run(state), cancellationToken: AbortToken);

        // then
        var wallet = $"wallet:{id}";
        resources.Should().Equal(wallet, wallet, wallet, wallet, "seed", "seed", "seed", "seed");
        runs.Should().Be(12);

        Task _Run(int count = 1)
        {
            runs += count;

            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(typeof(LockKeyExtensions))]
    [InlineData(typeof(DistributedLockExtensions))]
    public Task should_check_the_lock_before_anything_else_in_every_member(Type extensions)
    {
        return ExtensionMembers.ShouldCheckTheReceiverFirstAsync(extensions);
    }

    [Fact]
    public Task should_pass_the_formed_resource_and_every_argument_to_the_string_member()
    {
        return ExtensionMembers.ShouldForwardToTheStringMemberAsync(
            ExtensionMembers.Of(typeof(LockKeyExtensions)).Where(method => !_TakesTransactionLocks(method)),
            type => Substitute.For([type], []),
            AbortToken
        );
    }

    [Fact]
    public async Task should_take_the_formed_resource_in_the_mode_the_transaction_lock_member_names()
    {
        foreach (var method in ExtensionMembers.Of(typeof(LockKeyExtensions)).Where(_TakesTransactionLocks))
        {
            // given
            var locks = Substitute.For<IUnitOfWorkTransactionLocks>();
            locks.ReturnsForAll(true);
            locks.ReturnsForAll(new ValueTask<bool>(true));
            var unitOfWork = Substitute.For<IUnitOfWork>();
            unitOfWork.GetFeature<IUnitOfWorkTransactionLocks>().Returns(locks);
            unitOfWork
                .GetOrAdd(locks, Arg.Any<Func<IUnitOfWork, IUnitOfWorkTransactionLocks, UnitOfWorkTransactionLocks>>())
                .Returns(call =>
                    call.Arg<Func<IUnitOfWork, IUnitOfWorkTransactionLocks, UnitOfWorkTransactionLocks>>()(
                        unitOfWork,
                        locks
                    )
                );
            var arguments = ExtensionMembers.CreateArguments(method, unitOfWork.TransactionLocks, AbortToken);

            // when
            await ExtensionMembers.InvokeAsync(method, arguments);

            // then
            var forwarded = ExtensionMembers.GetForwarded(method, arguments).ToList();
            var received = locks.ReceivedCalls().Should().ContainSingle($"{method} locks once").Which.GetArguments();
            var mode = method.Name.Contains("Shared", StringComparison.Ordinal)
                ? DistributedLockMode.Read
                : DistributedLockMode.Write;

            received[0].Should().BeSameAs(unitOfWork);
            received[1]
                .Should()
                .BeAssignableTo<IReadOnlyList<DistributedReadWriteLockRequest>>()
                .Which.Should()
                .Equal(new DistributedReadWriteLockRequest((string)forwarded[0]!, mode));
            received.Skip(2).Should().Equal(forwarded.Skip(1), $"{method} passes what it was given");
        }
    }

    private static bool _TakesTransactionLocks(MethodInfo method)
    {
        return method.GetParameters()[0].ParameterType == typeof(UnitOfWorkTransactionLocks);
    }
}
