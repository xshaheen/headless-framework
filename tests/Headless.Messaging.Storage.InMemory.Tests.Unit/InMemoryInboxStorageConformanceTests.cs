// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Persistence;
using Headless.Messaging.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryInboxStorageConformanceTests : InboxStorageConformanceTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        setup.UseInMemoryStorage();
        setup.Services.AddSingleton<TimeProvider>(_clock);
    }

    protected override Task<DateTimeOffset> GetStoreUtcNowAsync(IServiceProvider provider) =>
        Task.FromResult(_clock.GetUtcNow());

    protected override Task AgeReceivedRowAsync(
        IServiceProvider provider,
        Guid storageId,
        TimeSpan storedFor,
        TimeSpan dueFor
    )
    {
        var row = ((InMemoryDataStorage)provider.GetRequiredService<IDataStorage>()).ReceivedMessages[storageId];
        row.Added = _clock.GetUtcNow() - storedFor;
        row.NextRetryAt = _clock.GetUtcNow() - dueFor;

        return Task.CompletedTask;
    }
}
