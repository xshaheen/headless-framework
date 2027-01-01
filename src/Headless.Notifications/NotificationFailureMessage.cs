// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.ComponentModel;
using Headless.Checks;
using Headless.Jobs;
using Headless.Messaging;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Reliability;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Notifications;

/// <summary>
/// Durable work item that carries one delivery failure to the application's
/// <see cref="INotificationDeliveryFailureHandler"/>.
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed record NotificationFailureMessage
{
    /// <summary>The durable Messaging contract name for this message.</summary>
    public const string MessageName = "headless.notifications.delivery_failure";

    /// <summary>Gets the failure, without any address or token.</summary>
    public required NotificationDeliveryFailure Failure { get; init; }
}

/// <summary>
/// Failure policy of the application's delivery-failure handler: any exception is tried again at once, and then ten
/// times over about four hours, so a handler survives an outage of its own database.
/// </summary>
internal sealed class NotificationFailureHandlerPolicy : FailurePolicy
{
    protected override void Configure(FailurePolicyBuilder policy) =>
        policy
            .Immediate(retries: 1)
            .Delayed(retries: 10, initialDelay: TimeSpan.FromSeconds(30), maxDelay: TimeSpan.FromHours(1));
}

/// <summary>Calls the application's handler in the tenant of the send, whichever delivery carried the failure.</summary>
internal sealed class NotificationFailureHandlerInvoker(IServiceScopeFactory scopeFactory, ICurrentTenant currentTenant)
{
    public async ValueTask InvokeAsync(NotificationDeliveryFailure failure, CancellationToken cancellationToken)
    {
        // Before the scope, so a DbContext the handler injects already reads the tenant's data.
        using var tenantScope = currentTenant.Change(NotificationFailureTenant.Of(failure));
        await using var scope = scopeFactory.CreateAsyncScope();

        var handler = scope.ServiceProvider.GetService<INotificationDeliveryFailureHandler>()
            ?? throw new InvalidOperationException(
                "A notification delivery failure arrived, but this host has no INotificationDeliveryFailureHandler. Call "
                    + "setup.UseDeliveryFailureHandler<THandler>() in every host that runs notification sends or callbacks."
            );

        await handler.HandleAsync(failure, cancellationToken).ConfigureAwait(false);
    }
}

internal static class NotificationFailureTenant
{
    /// <summary>The tenant of the send, or <see langword="null"/> for host scope, which the ledger stores as empty.</summary>
    public static string? Of(NotificationDeliveryFailure failure) =>
        string.IsNullOrEmpty(failure.Key.TenantId) ? null : failure.Key.TenantId;
}

/// <summary>Hands each failure delivered through the Messaging queue lane to the application's handler.</summary>
/// <remarks>
/// It has no <see cref="QueueConsumerAttribute"/>, because the build would then register it, and create its queue, in
/// every host that delivers through Messaging. <see cref="NotificationFailureModule"/> adds it when there is a handler.
/// </remarks>
internal sealed class NotificationFailureConsumer(NotificationFailureHandlerInvoker invoker)
    : IConsume<NotificationFailureMessage>
{
    /// <summary>The durable consumer identity that <c>Tune</c> refers to.</summary>
    public const string Identity = "headless.notifications.delivery_failure";

    public async ValueTask<Result> HandleAsync(
        ConsumeContext<NotificationFailureMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        await invoker.InvokeAsync(context.Message.Failure, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}

/// <summary>Adds the failure consumer, for a host that delivers through Messaging and has a handler.</summary>
internal sealed class NotificationFailureModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog) =>
        catalog.AddQueueConsumer<NotificationFailureConsumer, NotificationFailureMessage>(
            NotificationFailureConsumer.Identity,
            static () => new NotificationFailureHandlerPolicy()
        );
}

/// <summary>Hands each failure delivered through Jobs to the application's handler.</summary>
[Job(Identity, FailurePolicy = typeof(NotificationFailureHandlerPolicy))]
internal sealed class NotificationFailureJob(NotificationFailureHandlerInvoker invoker)
    : IJob<NotificationFailureMessage>
{
    /// <summary>The durable Jobs identity that <c>Tune</c> and configuration refer to.</summary>
    public const string Identity = "headless.notifications.delivery_failure";

    public async ValueTask<Result> HandleAsync(
        JobContext<NotificationFailureMessage> context,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(context);

        await invoker.InvokeAsync(context.Request.Failure, cancellationToken).ConfigureAwait(false);

        return Result.Success;
    }
}
