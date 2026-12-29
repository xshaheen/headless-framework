// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Jobs;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Transactions;

public sealed class UnitOfWorkJobsAccessorTests : TestBase
{
    private static readonly DateTimeOffset _NotDueAt = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_bind_the_enlisted_receivers_to_the_unit_when_jobs_is_registered()
    {
        // given — a Jobs host; the factory is the singleton every scope shares.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                (unitOfWork, _) =>
                {
                    // when
                    var scheduler = unitOfWork.Jobs;
                    var timeJobs = unitOfWork.TimeJobs;
                    var cronJobs = unitOfWork.CronJobs;

                    // then — bound facades, distinct from the injected autonomous singletons.
                    scheduler.Should().NotBeSameAs(provider.GetRequiredService<IJobScheduler>());
                    timeJobs.Should().NotBeSameAs(provider.GetRequiredService<ITimeJobManager>());
                    cronJobs.Should().NotBeSameAs(provider.GetRequiredService<ICronJobManager>());

                    // and — bound once per unit: repeated reads hand back the same receivers.
                    unitOfWork.Jobs.Should().BeSameAs(scheduler);
                    unitOfWork.TimeJobs.Should().BeSameAs(timeJobs);
                    unitOfWork.CronJobs.Should().BeSameAs(cronJobs);
                    return Task.CompletedTask;
                },
                AbortToken
            );
    }

    [Fact]
    public async Task should_refuse_the_accessor_on_a_unit_that_already_completed()
    {
        // given — the receivers live as unit-local state, which a terminal unit no longer accepts.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var unitOfWork = await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync((unit, _) => Task.FromResult(unit), AbortToken);

        // when
        var act = () => unitOfWork.Jobs;

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*Completed*");
    }

    [Fact]
    public async Task should_name_the_registration_when_jobs_is_not_registered()
    {
        // given — a host with the unit of work but no Jobs setup.
        var services = new ServiceCollection();
        services.AddUnitOfWork();
        await using var provider = services.BuildServiceProvider();
        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                (unitOfWork, _) =>
                {
                    // when
                    var act = () => unitOfWork.Jobs;

                    // then
                    act.Should().Throw<InvalidOperationException>().WithMessage("*AddHeadlessJobs*");
                    return Task.CompletedTask;
                },
                AbortToken
            );
    }

    [Fact]
    public async Task should_refuse_an_enlisted_schedule_on_a_resource_less_unit_before_any_effect()
    {
        // given — the enlisted receiver over a unit that carries nothing to enlist in: it must refuse rather
        // than write autonomously, and say which receiver would.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessJobs(options => options.DisableBackgroundServices());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        await provider
            .GetRequiredService<IUnitOfWorkFactory>()
            .RunAsync(
                async (unitOfWork, _) =>
                {
                    var job = new TimeJobEntity
                    {
                        Id = Guid.NewGuid(),
                        Function = "accessor-test",
                        Description = "accessor-test",
                        Request = [],
                        ScheduledAt = _NotDueAt,
                    };

                    // when
                    var act = () => unitOfWork.TimeJobs.AddAsync(job, AbortToken);

                    // then
                    await act.Should()
                        .ThrowAsync<InvalidOperationException>()
                        .WithMessage(
                            "*requires the unit of work to carry a live relational resource*injected scheduler*"
                        );
                },
                AbortToken
            );
    }
}
