// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Primitives;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Messaging;

/// <summary>
/// The <see cref="MessageConsumerDispatch"/> of every consumer class that has one constructor and nothing around its
/// <see cref="IConsume{TMessage}.ConsumeAsync"/> call: no lifecycle hooks and nothing to release. The build generates a
/// dispatch for any other class.
/// </summary>
/// <typeparam name="TConsumer">The consumer class.</typeparam>
/// <typeparam name="TMessage">The one message it consumes.</typeparam>
internal static class ConsumerDispatch<
    [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TConsumer,
    TMessage
>
    where TConsumer : class, IConsume<TMessage>
    where TMessage : class
{
    // Built on first use, so a consumer the container always supplies never pays for it. A racing first use builds two
    // equivalent factories, and either one is correct.
    private static ObjectFactory<TConsumer>? _create;

    public static async ValueTask<Result> RunAsync(
        IServiceProvider services,
        ConsumeContext context,
        CancellationToken cancellationToken
    )
    {
        // An instance of the container belongs to the scope, and one that is made here has nothing to release.
        var consumer = services.GetService<TConsumer>()
            ?? (_create ??= ActivatorUtilities.CreateFactory<TConsumer>(Type.EmptyTypes))(services, arguments: null);

        if (context is not ConsumeContext<TMessage> typed)
        {
            throw new InvalidOperationException(
                $"Consumer {typeof(TConsumer).FullName?.Replace('+', '.')} does not consume {context.MessageType.FullName}."
            );
        }

        return await consumer.ConsumeAsync(typed, cancellationToken).ConfigureAwait(false);
    }
}
