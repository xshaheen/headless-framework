// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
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
}
