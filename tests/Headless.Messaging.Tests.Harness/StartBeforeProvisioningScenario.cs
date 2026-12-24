// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// The scenario every transport that provisions its topology with <c>resources provision</c> shares: a host started
/// before the deployment provisioned starts, reports the missing subscription and holds readiness naming what is
/// missing, keeps its broker reachable, and once the deployment provisions, consumes on the same host and turns healthy,
/// without a restart.
/// </summary>
/// <remarks>
/// A consumer client that finds its objects missing leaves its subscription degraded, and the transport check rebuilds
/// it. The scenario runs that check every second instead of every 30, so the recovery it waits for takes as long as
/// the broker needs and not as long as the cadence; <see cref="RecoveryWindow"/> covers the broker's own join. One
/// caller keeps the host's own cadence, so the recovery is also held to that window at the pace an application runs.
/// The host's <see cref="ILoggerFactory"/> must be the default one, because the scenario listens on it for the report.
/// </remarks>
[PublicAPI]
public static class StartBeforeProvisioningScenario
{
    /// <summary>The event the consumer register logs when a subscription's broker objects are missing.</summary>
    public const int ConsumerTopologyMissingEventId = 4147;

    /// <summary>How long the rebuilt consumer may take to receive a message and report healthy.</summary>
    public static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan _TransportCheckInterval = TimeSpan.FromSeconds(1);

    /// <summary>Runs the scenario on <paramref name="provider"/>, a host whose topology the broker does not hold yet.</summary>
    /// <param name="provider">The unstarted host.</param>
    /// <param name="missing">The wildcard pattern the readiness failure names, such as <c>*queue 'orders' does not exist*</c>.</param>
    /// <param name="publishAsync">Publishes one message the host's consumer receives once provisioned.</param>
    /// <param name="received">Completes once the consumer received that message.</param>
    /// <param name="cancellationToken">Cancels the scenario.</param>
    /// <param name="beforeProvisioningAsync">Checks what the started host left on the broker before the deployment ran.</param>
    /// <param name="describe">Describes what the host did, for a recovery that never comes.</param>
    /// <param name="keepHostCheckInterval">
    /// Leaves the transport check on the host's own 30-second cadence instead of the scenario's one second.
    /// </param>
    public static async Task RunAsync(
        IServiceProvider provider,
        string missing,
        Func<CancellationToken, Task> publishAsync,
        Func<Task> received,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeProvisioningAsync = null,
        Func<string>? describe = null,
        bool keepHostCheckInterval = false
    )
    {
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var register = provider.GetRequiredService<IConsumerRegister>();
        var connectivity = provider.GetRequiredService<TransportConnectivity>();
        var warmup = provider
            .GetServices<IWarmup>()
            .Should()
            .ContainSingle(w => string.Equals(w.Name, "Resources", StringComparison.Ordinal))
            .Which;

        // Added before the start, so the report of a client that finds the topology missing only after it turned ready
        // is heard too.
        using var topologyMissing = new TopologyMissingSignal();
        provider.GetRequiredService<ILoggerFactory>().AddProvider(topologyMissing);
        var failuresBefore = connectivity.FailureMark;

        if (!keepHostCheckInterval)
        {
            provider.SetTransportCheckInterval(_TransportCheckInterval);
        }

        // when — the host starts against a reachable broker that lacks its topology
        await bootstrapper.BootstrapAsync(cancellationToken).ConfigureAwait(false);

        // then — messaging runs, the subscription reports what is missing, and readiness holds naming the deploy step
        bootstrapper.IsStarted.Should().BeTrue("a missing topology holds readiness, it does not stop messaging");
        var reported = await Record
            .ExceptionAsync(() => topologyMissing.Reported.WaitAsync(RecoveryWindow, cancellationToken))
            .ConfigureAwait(false);
        reported
            .Should()
            .BeNull(
                "a subscription whose topology is missing logs event {0}{1}{2}",
                ConsumerTopologyMissingEventId,
                Environment.NewLine,
                describe?.Invoke() ?? string.Empty
            );
        // Readiness is the observable status. The register's own flag is not asserted here: the transport check's first
        // pass rebuilds the degraded subscription, and the replacement reads healthy until its client fails again.
        await FluentActions
            .Awaiting(() => warmup.WarmUpAsync(cancellationToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"{missing}resources provision*")
            .ConfigureAwait(false);

        // and — the broker answered, so it is reachable: a missing topology is no outage
        connectivity
            .FailureMark.Should()
            .Be(failuresBefore, "a broker that answered without the topology counts no broker failure");
        (await _BrokerStatusAsync(provider, cancellationToken).ConfigureAwait(false)).Should().Be(HealthStatus.Healthy);

        if (beforeProvisioningAsync is not null)
        {
            await beforeProvisioningAsync(cancellationToken).ConfigureAwait(false);
        }

        // and when — the deployment provisions, and a message waits for the consumer
        await provider.ProvisionResourcesAsync(cancellationToken).ConfigureAwait(false);
        await warmup.WarmUpAsync(cancellationToken).ConfigureAwait(false);
        await publishAsync(cancellationToken).ConfigureAwait(false);

        // A replacement listener can deliver before the register finishes its restart and clears the unhealthy flag.
        // Require both signals within the same recovery window, even when delivery wins that race.
        var delivery = received();
        var timeout = await Record
            .ExceptionAsync(() =>
                Eventually.UntilAsync(
                    async token =>
                    {
                        await delivery.WaitAsync(token).ConfigureAwait(false);
                        return register.IsHealthy();
                    },
                    timeout: RecoveryWindow,
                    cancellationToken: cancellationToken
                )
            )
            .ConfigureAwait(false);
        timeout
            .Should()
            .BeNull(
                "the rebuilt subscription receives the message and reports healthy once its topology exists{0}{1}",
                Environment.NewLine,
                describe?.Invoke() ?? string.Empty
            );
        bootstrapper.IsStarted.Should().BeTrue();
        (await _BrokerStatusAsync(provider, cancellationToken).ConfigureAwait(false)).Should().Be(HealthStatus.Healthy);
    }

    private static async Task<HealthStatus> _BrokerStatusAsync(
        IServiceProvider provider,
        CancellationToken cancellationToken
    )
    {
        var report = await provider
            .GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(
                static registration =>
                    string.Equals(registration.Name, MessagingHealthChecks.BrokerCheckName, StringComparison.Ordinal),
                cancellationToken
            )
            .ConfigureAwait(false);

        return report.Entries[MessagingHealthChecks.BrokerCheckName].Status;
    }

    /// <summary>Completes once the consumer register logs that a subscription's broker objects are missing.</summary>
    private sealed class TopologyMissingSignal : ILoggerProvider, ILogger
    {
        private readonly TaskCompletionSource _reported = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Reported => _reported.Task;

        public ILogger CreateLogger(string categoryName) => this;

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
            if (eventId.Id == ConsumerTopologyMissingEventId)
            {
                _reported.TrySetResult();
            }
        }

        public void Dispose() { }
    }
}
