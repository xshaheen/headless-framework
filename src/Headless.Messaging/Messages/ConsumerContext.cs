// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Messaging.Internal;
using Headless.UnitOfWork;

namespace Headless.Messaging;

/// <summary>A context for consumers, it used to be provider wrapper of method description and received message.</summary>
/// <remarks>Create a new instance of  <see cref="ConsumerContext" /> .</remarks>
/// <param name="descriptor">consumer method descriptor. </param>
/// <param name="message"> received message.</param>
internal sealed class ConsumerContext(
    ConsumerExecutorDescriptor descriptor,
    MediumMessage message,
    IUnitOfWork? unitOfWork = null,
    ResolvedCulture? resolvedCulture = null,
    IRuntimeMessageHandlerInvoker? runtimeHandler = null
)
{
    public ConsumerContext(ConsumerContext context)
        : this(
            context.ConsumerDescriptor,
            context.MediumMessage,
            context.UnitOfWork,
            context.ResolvedCulture,
            context.RuntimeHandler
        ) { }

    /// <summary>The inbox transaction's unit on the transactional tier; null otherwise.</summary>
    public IUnitOfWork? UnitOfWork { get; } = unitOfWork;

    /// <summary>
    /// Culture already resolved and entered by <see cref="SubscribeExecutor"/> for this attempt;
    /// <see langword="null"/> when the pipeline runs directly (every-instance delivery or direct pipeline tests).
    /// </summary>
    public ResolvedCulture? ResolvedCulture { get; } = resolvedCulture;

    /// <summary>
    /// The runtime subscription's handler <see cref="SubscribeExecutor"/> took when this attempt started;
    /// <see langword="null"/> for a declared consumer, and when the pipeline runs directly and looks the handler up.
    /// </summary>
    public IRuntimeMessageHandlerInvoker? RuntimeHandler { get; } = runtimeHandler;

    /// <summary>A descriptor of consumer information need to be performed.</summary>
    public ConsumerExecutorDescriptor ConsumerDescriptor { get; } = Argument.IsNotNull(descriptor);

    /// <summary>Consumer received medium message.</summary>
    public MediumMessage MediumMessage { get; } = Argument.IsNotNull(message);

    /// <summary>Consumer received message.</summary>
    public Message DeliverMessage => MediumMessage.Origin;
}
