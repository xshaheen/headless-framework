// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>
/// The lock-name contract every provider keeps: <see cref="DistributedLockOptions.KeyPrefix"/> stands in front of the
/// resource, whichever provider the host uses. Names are compared by contention, because two hosts exclude each other
/// exactly when they build the same name.
/// </summary>
public abstract class DistributedLockKeyPrefixTestsBase : TestBase
{
    private static readonly DistributedLockAcquireOptions _NoWait = new() { AcquireTimeout = TimeSpan.Zero };

    /// <summary>Selects the provider. The provider reads and writes one store for every host a test builds.</summary>
    protected abstract void UseProvider(HeadlessDistributedLocksSetupBuilder setup);

    /// <summary>Registers what the provider needs beside its <c>Use*</c> call, such as a shared connection or store.</summary>
    protected virtual void ConfigureServices(IServiceCollection services) { }

    /// <summary>
    /// Whether <c>Headless:Prefix</c> stands in front of the key prefix. A provider whose locks are scoped to a database
    /// ignores it, because the database already keeps environments apart.
    /// </summary>
    protected abstract bool AppliesHostPrefix { get; }

    [Fact]
    public async Task should_put_the_shared_key_prefix_in_front_of_the_resource()
    {
        // given: both hosts spell one name, split differently between the prefix and the resource
        var (prefix, resource) = (_NewPrefix(), _NewResource());
        await using var longPrefix = _BuildHost(options => options.KeyPrefix = prefix + "billing:");
        await using var shortPrefix = _BuildHost(options => options.KeyPrefix = prefix);

        // then
        await _AssertSameLocksAsync(longPrefix, resource, shortPrefix, "billing:" + resource);
    }

    [Fact]
    public async Task should_let_hosts_with_different_key_prefixes_hold_one_resource()
    {
        // given
        var resource = _NewResource();
        await using var first = _BuildHost(options => options.KeyPrefix = _NewPrefix());
        await using var second = _BuildHost(options => options.KeyPrefix = _NewPrefix());

        // then
        await _AssertIndependentLocksAsync(first, resource, second, resource);
    }

    [Fact]
    public async Task should_exclude_hosts_that_share_a_key_prefix()
    {
        // given
        var (prefix, resource) = (_NewPrefix(), _NewResource());
        await using var first = _BuildHost(options => options.KeyPrefix = prefix);
        await using var second = _BuildHost(options => options.KeyPrefix = prefix);

        // then
        await _AssertSameLocksAsync(first, resource, second, resource);
    }

    [Fact]
    public async Task should_read_the_key_prefix_from_the_shared_section()
    {
        // given: one name split differently, so two hosts that both ignore the prefix do not contend
        var (prefix, resource) = (_NewPrefix(), _NewResource());
        await using var configured = _BuildHost(configure: null, configuredKeyPrefix: prefix + "billing:");
        await using var inCode = _BuildHost(options => options.KeyPrefix = prefix);

        // then
        await _AssertSameLocksAsync(configured, resource, inCode, "billing:" + resource);
    }

    [Fact]
    public async Task should_name_locks_with_the_default_key_prefix_when_none_is_set()
    {
        // given: the literal, because a deployed host already holds locks under it
        var resource = _NewResource();
        await using var unconfigured = _BuildHost(configure: null);
        await using var literal = _BuildHost(options => options.KeyPrefix = "distributed-lock:");

        // then
        await _AssertSameLocksAsync(unconfigured, resource, literal, resource);
    }

    [Fact]
    public async Task should_put_the_host_prefix_in_front_once_or_not_at_all()
    {
        // given
        var hostPrefix = "env" + Faker.Random.AlphaNumeric(8).ToLowerInvariant();
        var (prefix, resource) = (_NewPrefix(), _NewResource());
        await using var prefixed = _BuildHost(options => options.KeyPrefix = prefix, hostPrefix);
        await using var withHostPrefix = _BuildHost(options => options.KeyPrefix = $"{hostPrefix}:{prefix}");
        await using var withoutHostPrefix = _BuildHost(options => options.KeyPrefix = prefix);

        // then
        var (same, other) = AppliesHostPrefix
            ? (withHostPrefix, withoutHostPrefix)
            : (withoutHostPrefix, withHostPrefix);

        await _AssertSameLocksAsync(prefixed, resource, same, resource);
        await _AssertIndependentLocksAsync(prefixed, resource, other, resource);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_stop_the_host_when_the_shared_key_prefix_is_empty(string keyPrefix)
    {
        // given
        await using var host = _BuildHost(options => options.KeyPrefix = keyPrefix);

        // when
        var act = () => host.GetRequiredService<IAsyncStartupValidator>().ValidateAsync(AbortToken);

        // then
        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should()
            .Contain(nameof(DistributedLockOptions.KeyPrefix));
    }

    /// <summary>Asserts that each lock kind the provider offers contends between the two hosts.</summary>
    private async Task _AssertSameLocksAsync(
        ServiceProvider first,
        string firstResource,
        ServiceProvider second,
        string secondResource
    )
    {
        foreach (var kind in _KindsOf(first))
        {
            var held = await _TryHoldAsync(first, kind, firstResource);
            held.Should().NotBeNull($"a free {kind} can be taken");
            (await _TryHoldAsync(second, kind, secondResource)).Should().BeNull($"the first host holds the {kind}");

            await held!.ReleaseAsync();
            var reacquired = await _TryHoldAsync(second, kind, secondResource);
            reacquired.Should().NotBeNull($"the first host released the {kind}");
            await reacquired!.ReleaseAsync();
        }
    }

    /// <summary>Asserts that both hosts hold each lock kind the provider offers at the same time.</summary>
    private async Task _AssertIndependentLocksAsync(
        ServiceProvider first,
        string firstResource,
        ServiceProvider second,
        string secondResource
    )
    {
        foreach (var kind in _KindsOf(first))
        {
            var firstHeld = await _TryHoldAsync(first, kind, firstResource);
            var secondHeld = await _TryHoldAsync(second, kind, secondResource);

            firstHeld.Should().NotBeNull($"a free {kind} can be taken");
            secondHeld.Should().NotBeNull($"the other host's {kind} has another name");
            await firstHeld!.ReleaseAsync();
            await secondHeld!.ReleaseAsync();
        }
    }

    private static IEnumerable<LockKind> _KindsOf(ServiceProvider host)
    {
        yield return LockKind.Lock;
        yield return LockKind.WriteLock;

        if (host.GetService<IDistributedSemaphoreProvider>() is not null)
        {
            yield return LockKind.Semaphore;
        }
    }

    private async Task<IDistributedLease?> _TryHoldAsync(ServiceProvider host, LockKind kind, string resource)
    {
        return kind switch
        {
            LockKind.WriteLock => await host.GetRequiredService<IDistributedReadWriteLock>()
                .TryAcquireWriteLockAsync(resource, _NoWait, AbortToken),
            LockKind.Semaphore => await host.GetRequiredService<IDistributedSemaphoreProvider>()
                .CreateSemaphore(resource, maxCount: 1)
                .TryAcquireAsync(_NoWait, AbortToken),
            _ => await host.GetRequiredService<IDistributedLock>().TryAcquireAsync(resource, _NoWait, AbortToken),
        };
    }

    private ServiceProvider _BuildHost(
        Action<DistributedLockOptions>? configure,
        string? hostPrefix = null,
        string? configuredKeyPrefix = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        ConfigureServices(services);

        if (hostPrefix is not null)
        {
            services.ConfigureHeadlessPrefix(hostPrefix);
        }

        services.AddHeadlessDistributedLocks(setup =>
        {
            if (configuredKeyPrefix is not null)
            {
                services.AddSingleton<IConfiguration>(
                    new ConfigurationBuilder()
                        .AddInMemoryCollection([
                            KeyValuePair.Create("Headless:DistributedLocks:KeyPrefix", (string?)configuredKeyPrefix),
                        ])
                        .Build()
                );
                setup.ConfigureOptions();
            }

            if (configure is not null)
            {
                setup.ConfigureOptions(configure);
            }

            UseProvider(setup);
        });

        return services.BuildServiceProvider();
    }

    private string _NewPrefix() => $"prefix-{Faker.Random.AlphaNumeric(8)}:";

    private string _NewResource() => $"orders-{Faker.Random.AlphaNumeric(10)}";

    private enum LockKind
    {
        Lock,
        WriteLock,
        Semaphore,
    }
}
