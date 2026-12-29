// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.DistributedLocks;
using Headless.DistributedLocks.InMemory;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class SetupTests : TestBase
{
    [Fact]
    public void should_resolve_the_local_release_signal_and_contribute_no_messaging_when_no_transport_is_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // then - releases wake only this process's waiters; the lock package declares no messaging
        provider.GetRequiredService<IDistributedLock>().Should().NotBeNull();
        provider
            .GetRequiredService<IDistributedLockReleaseSignal>()
            .Should()
            .BeOfType<LocalDistributedLockReleaseSignal>();
        services
            .Should()
            .NotContain(static d =>
                string.Equals(d.ServiceType.Name, "MessagingModuleContribution", StringComparison.Ordinal)
            );
    }

    [Fact]
    public void should_reference_no_messaging_assembly_from_the_lock_package()
    {
        // when
        var referenced = typeof(IDistributedLockReleaseSignal).Assembly.GetReferencedAssemblies();

        // then - the cross-host wake-up lives in a bridge package, so the lock package can ship without messaging
        referenced
            .Should()
            .NotContain(static name => name.Name!.StartsWith("Headless.Messaging", StringComparison.Ordinal));
    }

    [Fact]
    public async Task should_announce_each_release_through_a_release_signal_registered_before_the_locks()
    {
        // given - an application transport registered first, which the default must not replace
        var signal = Substitute.For<IDistributedLockReleaseSignal>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(signal);
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(10);
        var handle = await locks.TryAcquireAsync(resource, cancellationToken: AbortToken);
        handle.Should().NotBeNull();

        // when
        await locks.ReleaseAsync(resource, handle!.LeaseId, AbortToken);

        // then
        signal.Received(1).Announce(resource, handle.LeaseId);
    }

    [Fact]
    public void should_apply_a_cross_cutting_extension_after_the_provider()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        var replacement = Substitute.For<IDistributedLockReleaseSignal>();

        // when - registered before the provider in the callback, but applied after it
        services.AddHeadlessDistributedLocks(setup =>
        {
            setup.RegisterCrossCuttingExtension(s => s.Replace(ServiceDescriptor.Singleton(replacement)));
            setup.UseInMemory();
        });
        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });

        // then - the cross-cutting extension replaced the default the provider registered, and did not count as a
        // second provider
        provider.GetRequiredService<IDistributedLockReleaseSignal>().Should().BeSameAs(replacement);
    }

    [Fact]
    public void should_run_only_the_last_release_signal_between_the_provider_and_the_cross_cutting_extensions()
    {
        // given
        var services = new ServiceCollection();
        var log = new List<string>();

        // when - registered in the reverse of the order they apply in
        services.AddHeadlessDistributedLocks(setup =>
        {
            setup.RegisterCrossCuttingExtension(_ => log.Add("cross-cutting"));
            setup.RegisterReleaseSignal(_ => log.Add("replaced"));
            setup.RegisterReleaseSignal(x =>
                log.Add(x.Any(d => d.ServiceType == typeof(IDistributedLock)) ? "last, after the provider" : "last")
            );
            setup.UseInMemory();
        });

        // then
        log.Should().Equal("last, after the provider", "cross-cutting");
    }

    [Fact]
    public async Task should_not_log_the_absent_cross_host_signal_when_the_provider_runs_in_one_process()
    {
        // given
        using var logs = new RecordingLoggerProvider();
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.AddProvider(logs));
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(10);
        var handle = await locks.TryAcquireAsync(resource, cancellationToken: AbortToken);
        handle.Should().NotBeNull();

        // when
        var act = async () => await locks.ReleaseAsync(resource, handle!.LeaseId, AbortToken);

        // then — an in-process lock has no other host to reach, so there is nothing to tell the operator.
        await act.Should().NotThrowAsync();
        logs.Entries.Select(static e => e.EventId.Name).Should().NotContain("CrossHostReleaseSignalAbsent");
    }

    [Fact]
    public async Task should_wake_a_waiter_in_this_process_on_release_when_no_transport_is_configured()
    {
        // given - a frozen clock, so the waiter's backoff poll never fires and only the release can wake it
        using var waiting = new EventSignalLoggerProvider("DelayBeforeRetry");
        var services = new ServiceCollection();
        services.AddLogging(builder => builder.SetMinimumLevel(LogLevel.Trace).AddProvider(waiting));
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
        var locks = provider.GetRequiredService<IDistributedLock>();
        var resource = Faker.Random.AlphaNumeric(10);
        var holder = await locks.TryAcquireAsync(resource, cancellationToken: AbortToken);
        holder.Should().NotBeNull();
        var waiter = locks.TryAcquireAsync(
            resource,
            new DistributedLockAcquireOptions { AcquireTimeout = TimeSpan.FromMinutes(1) },
            AbortToken
        );

        // The waiter logs its backoff only after it registers for wake-ups, so a release from here on reaches it.
        await waiting.Logged.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // when
        await locks.ReleaseAsync(resource, holder!.LeaseId, AbortToken);
        var acquired = await waiter.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);

        // then
        acquired.Should().NotBeNull();
    }

    [Fact]
    public void should_throw_when_no_provider_is_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        var act = () => services.AddHeadlessDistributedLocks(_ => { });

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*UseInMemory*UseRedis*UsePostgreSql*UseSqlServer*");
    }

    [Fact]
    public void should_throw_when_multiple_providers_are_configured()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();

        // when
        var act = () =>
            services.AddHeadlessDistributedLocks(setup =>
            {
                setup.UseInMemory();
                setup.UseInMemory();
            });

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*Multiple providers*");
    }

    [Fact]
    public void should_throw_when_add_headless_distributed_locks_is_called_twice()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());

        // when
        var act = () => services.AddHeadlessDistributedLocks(setup => setup.UseInMemory());

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*Multiple providers*");
    }

    [Fact]
    public void should_default_the_storage_schema_to_the_shared_headless_schema()
    {
        new DistributedLocksStorageOptions().Schema.Should().Be("headless");
    }

    [Fact]
    public async Task should_register_and_resolve_all_three_lock_primitives_for_custom_storage_provider()
    {
        // given
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup => setup.RegisterExtension(new CustomTypeStorageExtension()));

        await using var provider = services.BuildServiceProvider();

        // when
        var mutex = provider.GetRequiredService<IDistributedLock>();
        var rwLock = provider.GetRequiredService<IDistributedReadWriteLock>();
        var semaphore = provider.GetRequiredService<IDistributedSemaphoreProvider>();
        var listeners = provider.GetServices<IDistributedLockReleaseListener>().ToList();

        // then
        mutex.Should().NotBeNull();
        rwLock.Should().NotBeNull();
        semaphore.Should().NotBeNull();
        listeners.Should().HaveCount(3);

        await using var mutexHandle = await mutex.TryAcquireAsync("custom-mutex", cancellationToken: AbortToken);
        mutexHandle.Should().NotBeNull();

        await using var readHandle = await rwLock.TryAcquireReadLockAsync("custom-rw", cancellationToken: AbortToken);
        readHandle.Should().NotBeNull();

        await using var semHandle = await semaphore
            .CreateSemaphore("custom-sem", 2)
            .TryAcquireAsync(cancellationToken: AbortToken);
        semHandle.Should().NotBeNull();
    }

    [Fact]
    public async Task should_register_and_resolve_all_three_lock_primitives_using_storage_factories()
    {
        // given
        var lockStorage = new InMemoryDistributedLockStorage(TimeProvider.System);
        var rwStorage = new InMemoryDistributedReadWriteLockStorage(TimeProvider.System);
        var semaphoreStorage = new InMemoryDistributedSemaphoreStorage(TimeProvider.System);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessDistributedLocks(setup =>
            setup.RegisterExtension(new CustomFactoryStorageExtension(lockStorage, rwStorage, semaphoreStorage))
        );

        await using var provider = services.BuildServiceProvider();

        // when
        var mutex = provider.GetRequiredService<IDistributedLock>();
        var rwLock = provider.GetRequiredService<IDistributedReadWriteLock>();
        var semaphore = provider.GetRequiredService<IDistributedSemaphoreProvider>();

        // then
        await using var mutexHandle = await mutex.TryAcquireAsync("factory-mutex", cancellationToken: AbortToken);
        mutexHandle.Should().NotBeNull();

        await using var writeHandle = await rwLock.TryAcquireWriteLockAsync(
            "factory-rw",
            cancellationToken: AbortToken
        );
        writeHandle.Should().NotBeNull();

        await using var semHandle = await semaphore
            .CreateSemaphore("factory-sem", 1)
            .TryAcquireAsync(cancellationToken: AbortToken);
        semHandle.Should().NotBeNull();
    }

    [Fact]
    public void should_expose_storage_core_registration_helpers_as_public_api()
    {
        var type = typeof(DistributedLockCoreServiceCollectionExtensions);

        type.IsPublic.Should().BeTrue();
        type.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Select(m => m.Name)
            .Should()
            .Contain([
                nameof(DistributedLockCoreServiceCollectionExtensions.AddDistributedLockCore),
                nameof(DistributedLockCoreServiceCollectionExtensions.AddDistributedReadWriteLockCore),
                nameof(DistributedLockCoreServiceCollectionExtensions.AddDistributedSemaphoreCore),
            ]);
    }

    private sealed class CustomTypeStorageExtension : IDistributedLocksOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddDistributedLockCore<InMemoryDistributedLockStorage>();
            services.AddDistributedReadWriteLockCore<InMemoryDistributedReadWriteLockStorage>();
            services.AddDistributedSemaphoreCore<InMemoryDistributedSemaphoreStorage>();
        }
    }

    private sealed class CustomFactoryStorageExtension(
        IDistributedLockStorage lockStorage,
        IDistributedReadWriteLockStorage rwStorage,
        IDistributedSemaphoreStorage semaphoreStorage
    ) : IDistributedLocksOptionsExtension
    {
        public void AddServices(IServiceCollection services)
        {
            services.AddDistributedLockCore(_ => lockStorage);
            services.AddDistributedReadWriteLockCore(_ => rwStorage);
            services.AddDistributedSemaphoreCore(_ => semaphoreStorage);
        }
    }

    /// <summary>Completes <see cref="Logged"/> the first time any logger writes the named event.</summary>
    private sealed class EventSignalLoggerProvider(string eventName) : ILoggerProvider
    {
        private readonly TaskCompletionSource _logged = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Logged => _logged.Task;

        public ILogger CreateLogger(string categoryName) => new EventSignalLogger(eventName, _logged);

        public void Dispose() { }

        private sealed class EventSignalLogger(string eventName, TaskCompletionSource logged) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                if (string.Equals(eventId.Name, eventName, StringComparison.Ordinal))
                {
                    logged.TrySetResult();
                }
            }
        }
    }
}
