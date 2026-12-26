// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Primitives;
using Headless.Testing.Tests;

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
}
