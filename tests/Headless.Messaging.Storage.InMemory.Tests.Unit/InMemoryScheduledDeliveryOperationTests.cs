// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Headless.Messaging.Storage.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class InMemoryScheduledDeliveryOperationTests : ScheduledDeliveryOperationConformanceTests
{
    protected override TimeProvider CreateHistoryClock() =>
        new FakeTimeProvider(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));

    protected override Task AgeHistoryAsync(ServiceProvider provider, TimeSpan age)
    {
        ((FakeTimeProvider)provider.GetRequiredService<TimeProvider>()).Advance(age);
        return Task.CompletedTask;
    }

    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
        setup.UseInMemoryStorage();
    }
}
