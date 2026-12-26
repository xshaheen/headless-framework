// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging.Retry;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Internal;

/// <summary>
/// Perform user definition method of consumers.
/// </summary>
internal interface ISubscribeInvoker
{
    /// <summary>
    /// Invoke subscribe method with the consumer context.
    /// </summary>
    /// <param name="context">consumer execute context</param>
    /// <param name="cancellationToken">The object of <see cref="CancellationToken" />.</param>
    Task<ConsumerExecutedResult> InvokeAsync(ConsumerContext context, CancellationToken cancellationToken = default);

    Task<ConsumerExecutedResult> InvokeInScopeAsync(
        ConsumerContext context,
        IServiceProvider services,
        CancellationToken cancellationToken = default
    );
}

internal sealed class SubscribeInvoker(
    IMessageSerializer serializer,
    IConsumeMiddlewarePipeline executionPipeline,
    IOptions<MessagingOptions> messagingOptionsAccessor,
    IMessageClaimCheck? claimCheck = null
) : ISubscribeInvoker
{
    // A string payload is decoded here rather than by the serializer, so it must use the host's JSON options;
    // otherwise a configured naming policy or converter silently stops applying to that one path.
    private readonly JsonSerializerOptions _jsonOptions = messagingOptionsAccessor.Value.JsonSerializerOptions;

    public Task<ConsumerExecutedResult> InvokeAsync(
        ConsumerContext context,
        CancellationToken cancellationToken = default
    ) => _InvokeAsync(context, services: null, cancellationToken);

    public Task<ConsumerExecutedResult> InvokeInScopeAsync(
        ConsumerContext context,
        IServiceProvider services,
        CancellationToken cancellationToken = default
    ) => _InvokeAsync(context, services, cancellationToken);

    private async Task<ConsumerExecutedResult> _InvokeAsync(
        ConsumerContext context,
        IServiceProvider? services,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        var mediumMessage = context.MediumMessage;
        var descriptor = context.ConsumerDescriptor;

        var messageType = descriptor.MessageType
            ?? throw new InvalidOperationException(
                $"Consumer {descriptor.ConsumerType.Name} of message '{descriptor.MessageName}' declares no message type."
            );

        var messageInstance = await ResolveMessageAsync(
                serializer,
                _jsonOptions,
                claimCheck,
                mediumMessage.Origin,
                messageType,
                cancellationToken
            )
            .ConfigureAwait(false);

        return services is null
            ? await executionPipeline.ExecuteAsync(context, messageInstance, cancellationToken).ConfigureAwait(false)
            : await executionPipeline
                .ExecuteInScopeAsync(context, messageInstance, services, cancellationToken)
                .ConfigureAwait(false);
    }

    /// <summary>
    /// Turns a stored envelope into the consumer's message type, first reading a claimed body back through the claim
    /// check. The read payload is handed to the consumer only and never written back to <paramref name="origin"/>, so a
    /// later failure write stores the reference, not the body.
    /// </summary>
    /// <exception cref="MessageDeserializationException">The body is empty or cannot be read as <paramref name="messageType"/>.</exception>
    /// <exception cref="MessageClaimCheckException">The claimed body is missing or does not match its header.</exception>
    /// <exception cref="MessageClaimCheckUnavailableException">No claim check is registered on this host.</exception>
    internal static async ValueTask<object> ResolveMessageAsync(
        IMessageSerializer serializer,
        JsonSerializerOptions jsonOptions,
        IMessageClaimCheck? claimCheck,
        Message origin,
        Type messageType,
        CancellationToken cancellationToken
    )
    {
        if (!ClaimCheckEnvelope.IsClaimed(origin.Headers))
        {
            return DeserializeMessage(serializer, jsonOptions, origin, messageType);
        }

        var body = await ClaimCheckEnvelope.ReadAsync(claimCheck, origin, cancellationToken).ConfigureAwait(false);

        Message resolved;
        try
        {
            resolved = await serializer
                .DeserializeAsync(new TransportMessage(origin.Headers, body), messageType, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!RetryHelper.IsCancellation(ex, cancellationToken))
        {
            throw new MessageDeserializationException(
                $"Failed to deserialize the claimed body of message type {messageType.Name}.",
                ex
            );
        }

        return DeserializeMessage(serializer, jsonOptions, resolved, messageType);
    }

    /// <summary>
    /// Turns a stored envelope's body into the consumer's message type. A payload that cannot be read as that type, an
    /// empty body included, throws <see cref="MessageDeserializationException"/>, which no retry can fix.
    /// </summary>
    /// <param name="serializer">The host's message serializer.</param>
    /// <param name="jsonOptions">
    /// The host's JSON options. A string payload is decoded here rather than by the serializer, so it must use them;
    /// otherwise a configured naming policy or converter silently stops applying to that one path.
    /// </param>
    /// <param name="origin">The stored envelope.</param>
    /// <param name="messageType">The consumer's message type.</param>
    /// <exception cref="MessageDeserializationException">The body is empty or cannot be read as <paramref name="messageType"/>.</exception>
    internal static object DeserializeMessage(
        IMessageSerializer serializer,
        JsonSerializerOptions jsonOptions,
        Message origin,
        Type messageType
    )
    {
        object? messageInstance = null;
        var originValue = origin.Value;

        if (originValue != null)
        {
            try
            {
                if (serializer.IsJsonType(originValue))
                {
                    // Value is already a JsonElement
                    messageInstance = serializer.Deserialize(originValue, messageType);
                }
                else if (originValue is string jsonString)
                {
                    // Value is a JSON string - deserialize it
                    messageInstance = JsonSerializer.Deserialize(jsonString, messageType, jsonOptions);
                }
                else if (messageType.IsInstanceOfType(originValue))
                {
                    // Value is already the correct type
                    messageInstance = originValue;
                }
                else
                {
                    throw new MessageDeserializationException(
                        $"Unsupported message value type: {originValue.GetType().Name}. "
                            + $"Expected JSON string, JsonElement, or {messageType.Name}"
                    );
                }
            }
            catch (Exception ex) when (ex is not MessageDeserializationException)
            {
                throw new MessageDeserializationException(
                    $"Failed to deserialize message of type {messageType.Name}.",
                    ex
                );
            }
        }

        return messageInstance
            ?? throw new MessageDeserializationException(MessageDeserializationException.EmptyBody(messageType));
    }
}
