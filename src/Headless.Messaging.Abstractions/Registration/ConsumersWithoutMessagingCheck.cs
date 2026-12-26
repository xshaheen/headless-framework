// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.Messaging;

/// <summary>
/// Stops the start of a host that adds the consumers of <typeparamref name="TModule"/> and has no messaging to run them.
/// </summary>
/// <remarks>
/// A lifecycle service, because the module may be added before <c>AddHeadlessMessaging</c> and only the built host knows
/// whether that call came. It runs before any hosted service starts, and only when a host really starts, so a command that
/// provisions resources and exits is not stopped.
/// </remarks>
internal sealed class ConsumersWithoutMessagingCheck<TModule>(IServiceProviderIsService registered)
    : IHostedLifecycleService
    where TModule : IMessagingModule
{
    /// <exception cref="InvalidOperationException">The host never called <c>AddHeadlessMessaging</c>.</exception>
    public Task StartingAsync(CancellationToken cancellationToken)
    {
        // Only AddHeadlessMessaging registers it. This package cannot name the runtime's own types.
        if (registered.IsService(typeof(IRuntimeSubscriber)))
        {
            return Task.CompletedTask;
        }

        throw new InvalidOperationException(
            $"{typeof(TModule)} declares message consumers, and this host never calls AddHeadlessMessaging, so they would "
                + "receive nothing. Call services.AddHeadlessMessaging(...), before or after the module is added."
        );
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
