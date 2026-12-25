// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// Runs the cross-provider reader-writer conformance contract
/// (<see cref="DistributedReadWriteLockTestsBase"/>) against the SQL Server application-lock provider.
/// Backend-specific behavior lives in the sibling test classes; this class only wires the portable scenarios as facts.
/// </summary>
[Collection<SqlServerDistributedLockFixture>]
public sealed class SqlServerReaderWriterLockConformanceTests : DistributedReadWriteLockTestsBase
{
    private readonly ServiceProvider _services;
    private readonly IDistributedReadWriteLock _provider;

    public SqlServerReaderWriterLockConformanceTests(SqlServerDistributedLockFixture fixture)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup
                .ConfigureOptions(options => options.KeyPrefix = $"conformance:rw:{Faker.Random.AlphaNumeric(6)}:")
                .UseSqlServer(options =>
                {
                    options.ConnectionString = fixture.ConnectionString;
                    options.EnableFencing = false;
                })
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
        // SQL Server application locks are session-scoped and have no TTL lease, so there is no fake clock to
        // bridge. Acquire-timeout scenarios hit a real wall-clock deadline the lock enforces on its own, and the
        // scenarios await the acquire itself, so nothing here has to move time.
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
