// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Text.Json;
using Headless.Messaging.Internal;
using Headless.Messaging.Transport;
using MsgHeaders = Headless.Messaging.Headers;

namespace Headless.Messaging.Testing.Internal;

/// <summary>
/// Resolves CLR message types and deserializes observed payloads using host-scoped metadata first, avoiding static
/// cross-host short-name caches and supporting internal message types, plain <see cref="string"/> payloads, and
/// host-configured <see cref="IMessageSerializer"/> options.
/// </summary>
internal static class ObservedPayloadResolver
{
    internal static Type? ResolveType(
        IDictionary<string, string?> headers,
        MessageLane lane,
        IMessageMetadataRegistry? metadata = null,
        IConsumerRegistry? consumers = null,
        MethodMatcherCache? methodMatcherCache = null,
        MessageType? direction = null,
        MediumMessage? mediumMessage = null
    )
    {
        if (
            direction == MessageType.Subscribe
            && methodMatcherCache is not null
            && mediumMessage is not null
            && methodMatcherCache.TryGetStoredMessageExecutor(mediumMessage, out var descriptor)
            && descriptor.MessageType is { } consumerMessageType
        )
        {
            return consumerMessageType;
        }

        var typeName =
            headers.TryGetValue(MsgHeaders.Type, out var rawType) && !string.IsNullOrWhiteSpace(rawType)
                ? rawType
                : null;
        var messageName =
            headers.TryGetValue(MsgHeaders.MessageName, out var rawName) && !string.IsNullOrWhiteSpace(rawName)
                ? rawName
                : null;

        var consumerIdentity =
            headers.TryGetValue(MsgHeaders.ConsumerIdentity, out var rawConsumer)
            && !string.IsNullOrWhiteSpace(rawConsumer)
                ? rawConsumer
                : null;

        if (
            _TryResolveFromHostRegistries(
                metadata,
                consumers,
                messageName,
                lane,
                typeName,
                direction,
                consumerIdentity
            ) is
            { } hostType
        )
        {
            return hostType;
        }

        return typeName is null ? null : ResolveTypeName(typeName);
    }

    internal static Type? ResolveTypeName(string typeName)
    {
        if (string.Equals(typeName, nameof(String), StringComparison.Ordinal))
        {
            return typeof(string);
        }

        var direct = Type.GetType(typeName);
        if (direct is not null)
        {
            return direct;
        }

        Type? shortNameMatch = null;
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
            {
                continue;
            }

            foreach (var candidate in _GetLoadableTypes(assembly))
            {
                if (string.Equals(candidate.FullName, typeName, StringComparison.Ordinal))
                {
                    return candidate;
                }

                if (shortNameMatch is null && string.Equals(candidate.Name, typeName, StringComparison.Ordinal))
                {
                    shortNameMatch = candidate;
                }
            }
        }

        return shortNameMatch;
    }

    internal static (object Payload, Type PayloadType) ResolvePayload(
        object? originValue,
        Type? resolvedType,
        object fallback,
        IMessageSerializer? serializer,
        Action<Exception, string?>? onDeserializeFailure = null
    )
    {
        if (originValue is null)
        {
            return (fallback, fallback.GetType());
        }

        var isJsonObject = serializer?.IsJsonType(originValue) ?? (originValue is JsonElement);
        if (!isJsonObject && originValue is not string)
        {
            return (originValue, originValue.GetType());
        }

        if (originValue is string plainString && resolvedType == typeof(string))
        {
            return (plainString, typeof(string));
        }

        if (resolvedType is null)
        {
            return (fallback, fallback.GetType());
        }

        try
        {
            object? deserialized = null;
            if (isJsonObject)
            {
                deserialized =
                    serializer is not null ? serializer.Deserialize(originValue, resolvedType)
                    : originValue is JsonElement element ? element.Deserialize(resolvedType)
                    : null;
            }
            else if (originValue is string jsonString)
            {
                if (serializer is not null)
                {
                    using var document = JsonDocument.Parse(jsonString);
                    deserialized = serializer.Deserialize(document.RootElement, resolvedType);
                }
                else
                {
                    deserialized = JsonSerializer.Deserialize(jsonString, resolvedType);
                }
            }

            if (deserialized is not null)
            {
                return (deserialized, resolvedType);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            onDeserializeFailure?.Invoke(ex, resolvedType.FullName);
        }

        return (fallback, fallback.GetType());
    }

    private static Type? _TryResolveFromHostRegistries(
        IMessageMetadataRegistry? metadata,
        IConsumerRegistry? consumers,
        string? messageName,
        MessageLane lane,
        string? typeName,
        MessageType? direction,
        string? consumerIdentity
    )
    {
        var routes = metadata?.GetAll();
        var allConsumers = consumers?.GetAll();

        Type? exactConsumerMatch = null;
        Type? exactLaneTypeMatch = null;
        Type? anyLaneTypeMatch = null;
        Type? sameLaneConsumerIdentityMatch = null;
        Type? sameLaneConsumerMatch = null;
        Type? sameLaneMetadataMatch = null;
        Type? typeOnlyMatch = null;
        Type? anyLaneNameMatch = null;

        if (routes is not null)
        {
            foreach (var route in routes)
            {
                var matchesType = typeName is not null && _MatchesTypeName(route.MessageType, typeName);
                if (matchesType)
                {
                    typeOnlyMatch ??= route.MessageType;
                }

                if (
                    messageName is null
                    || !string.Equals(route.Route.MessageName, messageName, StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                if (route.Route.Lane == lane)
                {
                    if (matchesType)
                    {
                        exactLaneTypeMatch ??= route.MessageType;
                    }

                    sameLaneMetadataMatch ??= route.MessageType;
                }
                else
                {
                    if (matchesType)
                    {
                        anyLaneTypeMatch ??= route.MessageType;
                    }

                    anyLaneNameMatch ??= route.MessageType;
                }
            }
        }

        if (allConsumers is not null)
        {
            foreach (var consumer in allConsumers)
            {
                var matchesType = typeName is not null && _MatchesTypeName(consumer.MessageType, typeName);
                var matchesConsumerIdentity =
                    consumerIdentity is not null
                    && string.Equals(consumer.ConsumerIdentity, consumerIdentity, StringComparison.Ordinal);

                if (matchesType)
                {
                    typeOnlyMatch ??= consumer.MessageType;
                }

                if (
                    messageName is null
                    || !string.Equals(consumer.MessageName, messageName, StringComparison.OrdinalIgnoreCase)
                )
                {
                    continue;
                }

                if (consumer.Lane == lane)
                {
                    if (matchesType)
                    {
                        if (matchesConsumerIdentity)
                        {
                            exactConsumerMatch ??= consumer.MessageType;
                        }

                        exactLaneTypeMatch ??= consumer.MessageType;
                    }

                    if (matchesConsumerIdentity)
                    {
                        sameLaneConsumerIdentityMatch ??= consumer.MessageType;
                    }

                    sameLaneConsumerMatch ??= consumer.MessageType;
                }
                else
                {
                    if (matchesType)
                    {
                        anyLaneTypeMatch ??= consumer.MessageType;
                    }

                    anyLaneNameMatch ??= consumer.MessageType;
                }
            }
        }

        // Precedence across both registries:
        // 1. Exact (messageName, lane, typeName) match (preferring matching ConsumerIdentity when present)
        // 2. (messageName, anyLane, typeName) match
        // 3. (messageName, lane) match (preferring consumers on Subscribe and matching ConsumerIdentity when present)
        // 4. typeName-only match across host registrations
        // 5. (messageName, anyLane) fallback
        var sameLaneNameMatch =
            direction == MessageType.Subscribe
                ? sameLaneConsumerIdentityMatch ?? sameLaneConsumerMatch ?? sameLaneMetadataMatch
                : sameLaneMetadataMatch ?? sameLaneConsumerIdentityMatch ?? sameLaneConsumerMatch;

        return exactConsumerMatch
            ?? exactLaneTypeMatch
            ?? anyLaneTypeMatch
            ?? sameLaneNameMatch
            ?? typeOnlyMatch
            ?? anyLaneNameMatch;
    }

    private static bool _MatchesTypeName(Type type, string typeName) =>
        string.Equals(type.AssemblyQualifiedName, typeName, StringComparison.Ordinal)
        || string.Equals(type.FullName, typeName, StringComparison.Ordinal)
        || string.Equals(type.Name, typeName, StringComparison.Ordinal);

    private static IEnumerable<Type> _GetLoadableTypes(Assembly assembly)
    {
        try
        {
            return assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Where(static t => t is not null)!;
        }
    }
}
