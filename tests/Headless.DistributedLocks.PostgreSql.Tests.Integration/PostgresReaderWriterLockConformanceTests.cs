// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the cross-provider lock conformance contract (<see cref="DistributedReadWriteLockTestsBase"/>)
/// against the PostgreSQL advisory-lock provider. Backend-specific behavior lives in the sibling
/// test classes; this class only wires the provider and exposes the portable scenarios as facts.
/// </summary>
[Collection<PostgreSqlDistributedLockFixture>]
public sealed class PostgresReaderWriterLockConformanceTests : DistributedReadWriteLockTestsBase
{
    private readonly ServiceProvider _services;
    private readonly IDistributedReadWriteLock _provider;

    public PostgresReaderWriterLockConformanceTests(PostgreSqlDistributedLockFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = $"conformance:rw:{Faker.Random.AlphaNumeric(6)}:")
                .UsePostgreSql(options => options.ConnectionString = fixture.ConnectionString)
        );

        _services = services.BuildServiceProvider();
        _provider = _services.GetRequiredService<IDistributedReadWriteLock>();
    }

    protected override IDistributedReadWriteLock GetReaderWriterLockProvider(DistributedLockOptions? options = null)
    {
        return _provider;
    }

    protected override TimeProvider TimeProvider => TimeProvider.System;

    protected override Task AdvanceTimeAsync(TimeSpan amount, CancellationToken cancellationToken)
    {
        // Postgres advisory locks are session-scoped and have no TTL lease, so there is no fake clock to
        // bridge. The acquire-timeout, however, is a real wall-clock deadline the lock enforces on its own; the
        // exposed "throw when blocked" scenarios await the acquire itself, which completes when that real
        // deadline passes, so nothing here has to move time. TTL/auto-extend lease scenarios are not exposed here.
        return Task.CompletedTask;
    }

    protected override async ValueTask DisposeAsyncCore()
    {
        await _services.DisposeAsync();
        await base.DisposeAsyncCore();
    }

    // Cases a connection-scoped lock cannot satisfy are allow-listed, with reasons, in
    // tests/Headless.Testing.Tests.Unit/Conformance/ConformanceCaseAllowList.cs.
}
