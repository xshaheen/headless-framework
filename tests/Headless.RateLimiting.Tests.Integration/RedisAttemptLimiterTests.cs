// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Caching;
using Headless.RateLimiting;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StackExchange.Redis;

namespace Tests;

[Collection(nameof(RedisAttemptLimiterFixture))]
public sealed class RedisAttemptLimiterTests(RedisAttemptLimiterFixture fixture) : TestBase
{
    private static readonly string _SubjectKey = Convert.ToBase64String(
        Enumerable.Range(0, 32).Select(i => (byte)i).ToArray()
    );

    private readonly List<IHost> _hosts = [];
    private readonly List<ConnectionMultiplexer> _connections = [];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_admit_exactly_the_limit_across_two_processes_sharing_redis(bool rolling)
    {
        // given - two hosts with their own connections stand in for two replicas
        await _FlushAsync();
        var first = await _StartLimiterAsync();
        var second = await _StartLimiterAsync();
        var quota = new AttemptQuota(20, TimeSpan.FromHours(1)) { Lockout = rolling ? TimeSpan.FromMinutes(5) : null };
        var subject = Faker.Phone.PhoneNumber("+2010########");

        // when - 40 concurrent attempts, split between the replicas
        var attempts = Enumerable
            .Range(0, 40)
            .Select(i => (i % 2 == 0 ? first : second).AcquireAsync("pin-verify", subject, quota, AbortToken).AsTask());
        var results = await Task.WhenAll(attempts);

        // then
        results.Count(r => r.IsAllowed).Should().Be(20);
        results.Select(r => r.Count).Should().BeEquivalentTo(Enumerable.Range(1, 40).Select(i => (long)i));
    }

    [Fact]
    public async Task should_guard_rolling_resets_and_expire_the_lockout_across_replicas()
    {
        await _FlushAsync();
        var first = await _StartLimiterAsync();
        var second = await _StartLimiterAsync();
        var quota = new AttemptQuota(2, TimeSpan.FromHours(1)) { Lockout = TimeSpan.FromMinutes(10) };
        const string subject = "person@example.com";

        var earlier = await first.AcquireAsync("verify", subject, quota, AbortToken);
        var last = await second.AcquireAsync("verify", subject, quota, AbortToken);
        await first.ResetAsync(earlier, AbortToken);
        var locked = await second.PeekAsync("verify", subject, quota, AbortToken);
        locked.IsLockedOut.Should().BeTrue();
        locked.Count.Should().Be(2);
        last.RetryAfter.Should().Be(quota.Lockout!.Value);
        var key = (await _ScanKeysAsync()).Should().ContainSingle().Which;
        key.Should().NotContain(subject);
        var database = _Server().Multiplexer.GetDatabase();
        var ttl = await database.KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(last.RetryAfter);

        await first.ResetAsync(last, AbortToken);
        (await second.PeekAsync("verify", subject, quota, AbortToken)).Count.Should().Be(0);
        var fresh = await first.AcquireAsync("verify", subject, quota, AbortToken);
        fresh.Count.Should().Be(1);
        await second.AcquireAsync("verify", subject, quota, AbortToken);

        // Expire the fixture's key on the server without waiting for a wall-clock deadline.
        (await database.KeyExpireAsync(key, TimeSpan.Zero))
            .Should()
            .BeTrue();
        (await first.AcquireAsync("verify", subject, quota, AbortToken)).Count.Should().Be(1);
        await second.ResetAsync(fresh, AbortToken);
        (await first.PeekAsync("verify", subject, quota, AbortToken)).Count.Should().Be(1);
        (await second.ResetAsync("verify", subject, quota, AbortToken)).Should().BeTrue();
    }

    [Fact]
    public async Task should_fail_open_only_for_the_selected_call_when_redis_is_unavailable()
    {
        var limiter = await _StartLimiterAsync();
        await _connections.Single().CloseAsync();
        var quota = new AttemptQuota(1, TimeSpan.FromMinutes(1)) { Lockout = TimeSpan.FromMinutes(5) };
        var options = new AttemptAcquireOptions { StoreFailureBehavior = AttemptStoreFailureBehavior.FailOpen };

        var attempt = await limiter.AcquireAsync("upload", "subject", quota, options, AbortToken);

        attempt.IsAllowed.Should().BeTrue();
        attempt.IsFailOpen.Should().BeTrue();
        var closed = async () => await limiter.AcquireAsync("upload", "subject", quota, AbortToken);
        await closed.Should().ThrowAsync<AttemptLimiterUnavailableException>();
    }

    [Fact]
    public async Task should_never_write_the_subject_into_a_cache_key()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();
        var quota = new AttemptQuota(5, TimeSpan.FromMinutes(1));
        string[] subjects = ["+201012345678", "someone@example.com", "203.0.113.7", "2001:db8::1"];

        // when
        foreach (var subject in subjects)
        {
            await limiter.AcquireAsync("otp-delivery", subject, quota, AbortToken);
        }

        // then
        var keys = await _ScanKeysAsync();
        keys.Should().HaveCount(subjects.Length);
        keys.Should().AllSatisfy(key => key.Should().Contain("attempts:v1:otp-delivery:60:"));

        foreach (var subject in subjects)
        {
            keys.Should().NotContain(key => key.Contains(subject, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task should_expire_the_counter_when_its_window_closes()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();

        // when
        var result = await limiter.AcquireAsync(
            "otp-delivery",
            "+201012345678",
            new AttemptQuota(5, TimeSpan.FromHours(1)),
            AbortToken
        );

        // then
        var key = (await _ScanKeysAsync()).Single();
        var ttl = await _Server().Multiplexer.GetDatabase().KeyTimeToLiveAsync(key);
        ttl.Should().NotBeNull();
        ttl!.Value.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(result.RetryAfter);
    }

    [Fact]
    public async Task should_clear_the_counter_on_reset()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();
        var quota = new AttemptQuota(3, TimeSpan.FromMinutes(1));
        var attempt = await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken);

        // when
        await limiter.ResetAsync(attempt, AbortToken);

        // then
        (await _ScanKeysAsync())
            .Should()
            .BeEmpty();
    }

    [Fact]
    public async Task should_peek_without_creating_a_key_for_an_unseen_subject()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();

        // when
        var snapshot = await limiter.PeekAsync(
            "otp-delivery",
            "+201012345678",
            new AttemptQuota(5, TimeSpan.FromHours(1)),
            AbortToken
        );

        // then
        snapshot.Count.Should().Be(0);
        (await _ScanKeysAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task should_peek_without_changing_the_counter_value_or_its_expiry()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();
        var quota = new AttemptQuota(5, TimeSpan.FromHours(1));
        await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken);
        await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken);
        var key = (await _ScanKeysAsync()).Single();
        var database = _Server().Multiplexer.GetDatabase();
        var ttlBefore = await database.KeyTimeToLiveAsync(key);

        // when
        var snapshot = await limiter.PeekAsync("otp-delivery", "+201012345678", quota, AbortToken);

        // then - a read that re-armed the expiry would push the TTL back up
        snapshot.Count.Should().Be(2);
        ((long)await database.StringGetAsync(key)).Should().Be(2);
        var ttlAfter = await database.KeyTimeToLiveAsync(key);
        ttlAfter.Should().NotBeNull();
        ttlAfter!.Value.Should().BeLessThanOrEqualTo(ttlBefore!.Value);
    }

    [Fact]
    public async Task should_clear_the_current_window_when_an_operator_resets_by_subject()
    {
        // given
        await _FlushAsync();
        var limiter = await _StartLimiterAsync();
        var quota = new AttemptQuota(1, TimeSpan.FromHours(1));
        await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken);
        await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken);

        // when
        var removed = await limiter.ResetAsync("otp-delivery", "+201012345678", quota, AbortToken);

        // then
        removed.Should().BeTrue();
        (await _ScanKeysAsync()).Should().BeEmpty();
        (await limiter.AcquireAsync("otp-delivery", "+201012345678", quota, AbortToken)).IsAllowed.Should().BeTrue();
    }

    [Fact]
    public async Task should_count_in_the_named_redis_cache_when_cache_name_is_set()
    {
        // given - the default and the named cache share one server, told apart by their key prefixes
        await _FlushAsync();
        var limiter = await _StartNamedCacheLimiterAsync();

        // when
        var result = await limiter.AcquireAsync(
            "otp-delivery",
            "+201012345678",
            new AttemptQuota(5, TimeSpan.FromMinutes(1)),
            AbortToken
        );

        // then
        result.Count.Should().Be(1);
        var key = (await _ScanKeysAsync()).Should().ContainSingle().Which;
        key.Should().StartWith("limits:").And.Contain("attempts:v1:otp-delivery:60:");
    }

    private async Task<IAttemptLimiter> _StartNamedCacheLimiterAsync()
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        _connections.Add(connection);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessCaching(setup =>
        {
            setup.UseRedis(options =>
            {
                options.ConnectionMultiplexer = connection;
                options.KeyPrefix = "app:";
            });
            setup.AddNamed(
                "limits",
                instance =>
                    instance.UseRedis(options =>
                    {
                        options.ConnectionMultiplexer = connection;
                        options.KeyPrefix = "limits:";
                    })
            );
        });
        builder.Services.AddAttemptLimiter(options =>
        {
            options.SubjectKey = _SubjectKey;
            options.CacheName = "limits";
        });

        var host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync(AbortToken);

        return host.Services.GetRequiredService<IAttemptLimiter>();
    }

    private async Task<IAttemptLimiter> _StartLimiterAsync()
    {
        var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        _connections.Add(connection);

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddHeadlessCaching(setup =>
            setup.UseRedis(options => options.ConnectionMultiplexer = connection)
        );
        builder.Services.AddAttemptLimiter(options => options.SubjectKey = _SubjectKey);

        var host = builder.Build();
        _hosts.Add(host);
        await host.StartAsync(AbortToken);

        return host.Services.GetRequiredService<IAttemptLimiter>();
    }

    private IServer _Server()
    {
        var connection =
            _connections.Count > 0
                ? _connections[0]
                : throw new InvalidOperationException("Start a limiter before reading the keyspace.");

        return connection.GetServer(connection.GetEndPoints()[0]);
    }

    private async Task<List<string>> _ScanKeysAsync()
    {
        var keys = new List<string>();

        await foreach (var key in _Server().KeysAsync(pattern: "*").WithCancellation(AbortToken))
        {
            keys.Add(key.ToString());
        }

        return keys;
    }

    private async Task _FlushAsync()
    {
        await using var connection = await ConnectionMultiplexer.ConnectAsync(fixture.ConnectionString);
        await connection.GetServer(connection.GetEndPoints()[0]).FlushAllDatabasesAsync();
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync(CancellationToken.None);
            host.Dispose();
        }

        foreach (var connection in _connections)
        {
            await connection.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}
