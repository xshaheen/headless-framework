// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication;
using Headless.UnitOfWork;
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

    public Task RunUnitAsync(
        IUnitOfWorkFactory factory,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    ) => factory.RunAsync((unit, _) => operation(unit), cancellationToken);

    public async Task<TestUnit> BeginUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        new(await factory.BeginAsync(cancellationToken: cancellationToken));

    public async Task<TestUnit> BeginIncompatibleUnitAsync(
        IUnitOfWorkFactory factory,
        CancellationToken cancellationToken
    )
    {
        var resource = Substitute.For<IRelationalUnitOfWorkResource>();
        resource.IsOwned.Returns(true);

        return new(factory.Enlist(resource));
    }

    public Task<TestUnit> EnlistObservedUnitAsync(IUnitOfWorkFactory factory, CancellationToken cancellationToken) =>
        Task.FromResult(new TestUnit(factory.Enlist(Substitute.For<IUnitOfWorkResource>())));
}

public sealed class InMemoryAuthenticationConformanceTests()
    : AuthenticationConformanceTests<InMemoryAuthenticationFixture>(new InMemoryAuthenticationFixture());
