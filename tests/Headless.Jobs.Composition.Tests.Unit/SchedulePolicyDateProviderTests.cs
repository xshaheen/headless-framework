// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

/// <summary>Dates a registered provider supplies are stored with the policy that names it.</summary>
public sealed class SchedulePolicyDateProviderTests : TestBase
{
    [Fact]
    public async Task should_store_the_dates_a_named_provider_supplies()
    {
        await using var provider = _Host();
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        var stored = await scheduler.UpsertSchedulePolicyAsync(
            new SchedulePolicyBuilder("closures").ExcludeDatesFrom(_HolidayProvider.ProviderName).Build(),
            AbortToken
        );

        stored.ProvidedExcludedDates.Should().Equal(_HolidayProvider.Holiday);
    }

    [Fact]
    public async Task should_refuse_a_policy_that_names_an_unregistered_provider()
    {
        await using var provider = _Host();
        var scheduler = provider.GetRequiredService<IJobScheduler>();

        var act = () =>
            scheduler.UpsertSchedulePolicyAsync(
                new SchedulePolicyBuilder("closures").ExcludeDatesFrom("nowhere").Build(),
                AbortToken
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*nowhere*");
    }

    private static ServiceProvider _Host()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(
            new FakeTimeProvider(new DateTimeOffset(2026, 11, 5, 12, 0, 0, TimeSpan.Zero))
        );
        services.AddHeadlessJobs(static jobs =>
        {
            jobs.DisableBackgroundServices();
            jobs.AddScheduleDateProvider<_HolidayProvider>();
        });

        return services.BuildServiceProvider();
    }

    private sealed class _HolidayProvider : IScheduleDateProvider
    {
        public const string ProviderName = "holidays";
        public static readonly DateOnly Holiday = new(2026, 11, 6);

        public string Name => ProviderName;

        public ValueTask<IReadOnlyCollection<DateOnly>> GetExcludedDatesAsync(
            DateOnly from,
            DateOnly through,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult<IReadOnlyCollection<DateOnly>>([Holiday]);
        }
    }
}
