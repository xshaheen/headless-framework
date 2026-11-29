// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Messaging;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>
/// The scenario every transport that provisions its topology with <c>resources provision</c> shares: a host started
/// before the deployment provisioned starts, holds readiness naming what is missing, and once the deployment provisions,
/// turns ready and consumes on the same host, without a restart.
/// </summary>
/// <remarks>
/// A consumer client that finds its objects missing leaves its subscription degraded, and the transport check, which
/// runs every 30 seconds, rebuilds it; <see cref="RecoveryWindow"/> covers several checks and the broker's own join.
/// </remarks>
[PublicAPI]
public static class StartBeforeProvisioningScenario
{
    /// <summary>How long a published message may take to reach the rebuilt consumer.</summary>
    public static readonly TimeSpan RecoveryWindow = TimeSpan.FromSeconds(120);

    /// <summary>Runs the scenario on <paramref name="provider"/>, a host whose topology the broker does not hold yet.</summary>
    /// <param name="provider">The unstarted host.</param>
    /// <param name="missing">The wildcard pattern the readiness failure names, such as <c>*queue 'orders' does not exist*</c>.</param>
    /// <param name="publishAsync">Publishes one message the host's consumer receives once provisioned.</param>
    /// <param name="received">Completes once the consumer received that message.</param>
    /// <param name="cancellationToken">Cancels the scenario.</param>
    /// <param name="beforeProvisioningAsync">Checks what the started host left on the broker before the deployment ran.</param>
    /// <param name="describe">Describes what the host did, for a recovery that never comes.</param>
    public static async Task RunAsync(
        IServiceProvider provider,
        string missing,
        Func<CancellationToken, Task> publishAsync,
        Func<Task> received,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task>? beforeProvisioningAsync = null,
        Func<string>? describe = null
    )
    {
        var bootstrapper = provider.GetRequiredService<IBootstrapper>();
        var warmup = provider
            .GetServices<IWarmup>()
            .Should()
            .ContainSingle(w => string.Equals(w.Name, "Resources", StringComparison.Ordinal))
            .Which;

        // when — the host starts against a reachable broker that lacks its topology
        await bootstrapper.BootstrapAsync(cancellationToken).ConfigureAwait(false);

        // then — messaging runs, and readiness holds naming the deploy step
        bootstrapper.IsStarted.Should().BeTrue("a missing topology holds readiness, it does not stop messaging");
        await FluentActions
            .Awaiting(() => warmup.WarmUpAsync(cancellationToken))
            .Should()
            .ThrowAsync<ResourceProvisioningException>()
            .WithMessage($"{missing}resources provision*")
            .ConfigureAwait(false);

        if (beforeProvisioningAsync is not null)
        {
            await beforeProvisioningAsync(cancellationToken).ConfigureAwait(false);
        }

        // and when — the deployment provisions, and a message waits for the consumer
        await provider.ProvisionResourcesAsync(cancellationToken).ConfigureAwait(false);
        await warmup.WarmUpAsync(cancellationToken).ConfigureAwait(false);
        await publishAsync(cancellationToken).ConfigureAwait(false);

        // then — the host that started before provisioning consumes it
        var timeout = await Record
            .ExceptionAsync(() => received().WaitAsync(RecoveryWindow, cancellationToken))
            .ConfigureAwait(false);
        timeout
            .Should()
            .BeNull(
                "the transport check rebuilds the subscription once its topology exists{0}{1}",
                Environment.NewLine,
                describe?.Invoke() ?? string.Empty
            );
        bootstrapper.IsStarted.Should().BeTrue();
    }
}
