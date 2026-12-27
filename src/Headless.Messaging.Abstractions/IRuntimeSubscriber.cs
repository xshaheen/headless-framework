// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>
/// Attaches and detaches ephemeral runtime message handlers.
/// Runtime delegates share scoped DI, middleware, diagnostics, correlation, and failure semantics with class-based <see cref="IConsume{TMessage}" /> handlers.
/// </summary>
[PublicAPI]
public interface IRuntimeSubscriber
{
    /// <summary>
    /// Attaches a runtime handler for the specified message type.
    /// </summary>
    /// <typeparam name="TMessage">The message type handled by the runtime delegate.</typeparam>
    /// <param name="handler">The runtime delegate to execute for matching messages.</param>
    /// <param name="options">Optional overrides for message name, identity, concurrency, handler identity, and duplicate behavior.</param>
    /// <param name="cancellationToken">The cancellation token for the registration operation.</param>
    /// <returns>A handle that can be disposed to detach the runtime subscription.</returns>
    /// <remarks>
    /// A failed or cancelled registration leaves nothing attached, restores the previous handler when
    /// <see cref="RuntimeSubscriptionDuplicateBehavior.Replace"/> was requested, and can be repeated.
    /// Transports without the Bus lane (or without every-instance support when
    /// <see cref="RuntimeSubscriptionOptions.EveryInstance"/> is set) reject the subscription with
    /// <c>MessagingConfigurationException</c> before mutating state.
    /// Future deliveries stop as soon as the registration is detached.
    /// In-flight handler executions continue to completion with their existing scoped services.
    /// </remarks>
    ValueTask<RuntimeSubscriptionHandle> SubscribeAsync<TMessage>(
        RuntimeConsumeHandler<TMessage> handler,
        RuntimeSubscriptionOptions? options = null,
        CancellationToken cancellationToken = default
    )
        where TMessage : class;

    /// <summary>
    /// Detaches a previously attached runtime subscription.
    /// </summary>
    /// <param name="subscriptionId">The runtime subscription id returned by <see cref="SubscribeAsync{TMessage}" />.</param>
    /// <param name="cancellationToken">
    /// The cancellation token for acquiring the detach lock and removing the registration. Once the registration is
    /// removed, stopping the broker client completes without honouring this token so no client stays open without a
    /// handler.
    /// </param>
    /// <returns><see langword="true"/> when a subscription was detached; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// Detach is atomic for future deliveries and does not cancel handlers that are already in flight.
    /// </remarks>
    ValueTask<bool> UnsubscribeAsync(string subscriptionId, CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents a runtime message handler that executes inside the same scoped consume pipeline as class-based handlers.
/// </summary>
/// <typeparam name="TMessage">The message type handled by the delegate.</typeparam>
/// <param name="context">The typed consume context for the current message.</param>
/// <param name="services">The scoped services for the current execution.</param>
/// <param name="cancellationToken">The cancellation token for the current execution.</param>
[PublicAPI]
public delegate ValueTask RuntimeConsumeHandler<TMessage>(
    ConsumeContext<TMessage> context,
    IServiceProvider services,
    CancellationToken cancellationToken
)
    where TMessage : class;

/// <summary>
/// Controls how runtime subscription conflicts are handled.
/// </summary>
[PublicAPI]
public enum RuntimeSubscriptionDuplicateBehavior
{
    /// <summary>
    /// Reject duplicate registrations with an exception.
    /// </summary>
    Reject = 0,

    /// <summary>
    /// Ignore duplicate registrations and keep the existing subscription attached.
    /// </summary>
    Ignore = 1,

    /// <summary>
    /// Replace the existing duplicate registration with the new subscription.
    /// </summary>
    Replace = 2,
}

/// <summary>
/// Options used when attaching a runtime message handler to the broker subscription pipeline.
/// </summary>
[PublicAPI]
public sealed class RuntimeSubscriptionOptions
{
    /// <summary>
    /// Gets or sets the explicit message name to subscribe to: an exact name that follows the message name rules;
    /// patterns such as <c>orders.*</c> are refused.
    /// When omitted, the message name is resolved from configured mappings or deterministic conventions for the message type.
    /// </summary>
    public string? MessageName { get; init; }

    /// <summary>
    /// Gets or sets the subscription's consumer identity, which is also its Bus subscription name: runtime subscriptions
    /// with the same identity compete for each message, in whatever process attaches them.
    /// When omitted, the identity is derived from <see cref="HandlerId"/>.
    /// </summary>
    public string? Identity { get; init; }

    /// <summary>
    /// Gets or sets the concurrency limit for the runtime handler.
    /// Defaults to <c>1</c>.
    /// </summary>
    public byte Concurrency { get; init; } = 1;

    /// <summary>
    /// Gets or sets the deterministic identity of the handler delegate, used for diagnostics, duplicate detection, and the
    /// default <see cref="Identity"/>.
    /// This is required for anonymous or compiler-generated delegates because the default policy fails fast when the identity is not deterministic.
    /// </summary>
    public string? HandlerId { get; init; }

    /// <summary>
    /// Gets or sets how duplicate runtime registrations are handled.
    /// Defaults to <see cref="RuntimeSubscriptionDuplicateBehavior.Reject" /> so duplicate runtime registrations fail fast unless an explicit opt-out is chosen.
    /// </summary>
    public RuntimeSubscriptionDuplicateBehavior DuplicateBehavior { get; init; } =
        RuntimeSubscriptionDuplicateBehavior.Reject;

    /// <summary>
    /// Gets or sets whether this process receives every published message through a subscription of its own, instead of
    /// competing with the other processes that attach the same handler. Defaults to <see langword="false"/>.
    /// </summary>
    /// <remarks>
    /// Delivery is at most once and only while the subscription is attached: there is no backlog, no inbox row, and no
    /// retry, and a handler failure is logged and the message dropped. The transport must support every-instance
    /// subscriptions. The per-process subscription name is derived from <see cref="Identity"/>.
    /// </remarks>
    public bool EveryInstance { get; init; }
}

/// <summary>
/// Represents an attached runtime subscription registration.
/// </summary>
[PublicAPI]
public sealed class RuntimeSubscriptionHandle(Func<ValueTask> unsubscribe) : IAsyncDisposable
{
    private int _disposed;

    internal static RuntimeSubscriptionHandle Detached(
        string messageName,
        string identity,
        string handlerId,
        string? subscriptionId = null
    )
    {
        return new(() => ValueTask.CompletedTask)
        {
            MessageName = messageName,
            Identity = identity,
            HandlerId = handlerId,
            SubscriptionId = subscriptionId,
            IsAttached = false,
        };
    }

    internal static RuntimeSubscriptionHandle Attached(
        string subscriptionId,
        string messageName,
        string identity,
        string handlerId,
        Func<ValueTask> unsubscribe
    )
    {
        return new(unsubscribe)
        {
            MessageName = messageName,
            Identity = identity,
            HandlerId = handlerId,
            SubscriptionId = subscriptionId,
            IsAttached = true,
        };
    }

    /// <summary>
    /// Gets the runtime subscription id when the handler is attached.
    /// </summary>
    public string? SubscriptionId { get; private init; }

    /// <summary>
    /// Gets the resolved message name for the runtime handler.
    /// </summary>
    public string MessageName { get; private init; } = string.Empty;

    /// <summary>
    /// Gets the resolved consumer identity of the runtime handler, which is also its Bus subscription name.
    /// </summary>
    public string Identity { get; private init; } = string.Empty;

    /// <summary>
    /// Gets the deterministic handler identity for the runtime handler.
    /// </summary>
    public string HandlerId { get; private init; } = string.Empty;

    /// <summary>
    /// Gets a value indicating whether the subscription is currently attached.
    /// </summary>
    public bool IsAttached { get; private set; }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        try
        {
            await unsubscribe().ConfigureAwait(false);
        }
        finally
        {
            IsAttached = false;
        }
    }
}
