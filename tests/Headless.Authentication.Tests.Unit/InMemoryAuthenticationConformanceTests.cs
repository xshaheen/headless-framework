// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryAuthenticationFixture : IAuthenticationFixture
{
    public void ConfigureStorage(
        HeadlessAuthenticationSetupBuilder setup,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider
    )
    {
        setup.UseInMemory();
    }

    public Task ProvisionSchemaAsync(IServiceProvider services, CancellationToken cancellationToken) =>
        Task.CompletedTask;

    public Task AdvanceStoreClockAsync(
        TimeSpan by,
        string challengesTable,
        string sessionsTable,
        string authenticatorsTable,
        string recoveryCodesTable,
        FakeTimeProvider timeProvider,
        CancellationToken cancellationToken
    )
    {
        timeProvider.Advance(by);
        return Task.CompletedTask;
    }
}

public sealed class InMemoryAuthenticationConformanceTests()
    : AuthenticationConformanceTests<InMemoryAuthenticationFixture>(new InMemoryAuthenticationFixture());
