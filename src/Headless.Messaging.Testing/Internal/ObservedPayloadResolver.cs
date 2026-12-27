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

        if (_TryResolveFromHostRegistries(metadata, consumers, messageName, lane, typeName) is { } hostType)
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
        string? typeName
    )
    {
        if (metadata is not null)
        {
            var routes = metadata.GetAll();
            if (messageName is not null)
            {
                Type? laneNameMatch = null;
                Type? anyLaneNameMatch = null;

                foreach (var route in routes)
                {
                    if (!string.Equals(route.Route.MessageName, messageName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var matchesType = typeName is not null && _MatchesTypeName(route.MessageType, typeName);
                    if (route.Route.Lane == lane)
                    {
                        if (matchesType)
                        {
                            return route.MessageType;
                        }

                        laneNameMatch ??= route.MessageType;
                    }
                    else if (matchesType)
                    {
                        anyLaneNameMatch = route.MessageType;
                    }
                    else
                    {
                        anyLaneNameMatch ??= route.MessageType;
                    }
                }

                if (laneNameMatch is not null)
                {
                    return laneNameMatch;
                }

                if (anyLaneNameMatch is not null)
                {
                    return anyLaneNameMatch;
                }
            }

            if (typeName is not null)
            {
                foreach (var route in routes)
                {
                    if (_MatchesTypeName(route.MessageType, typeName))
                    {
                        return route.MessageType;
                    }
                }
            }
        }

        if (consumers is not null)
        {
            var allConsumers = consumers.GetAll();
            if (messageName is not null)
            {
                Type? laneNameMatch = null;
                Type? anyLaneNameMatch = null;

                foreach (var consumer in allConsumers)
                {
                    if (!string.Equals(consumer.MessageName, messageName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var matchesType = typeName is not null && _MatchesTypeName(consumer.MessageType, typeName);
                    if (consumer.Lane == lane)
                    {
                        if (matchesType)
                        {
                            return consumer.MessageType;
                        }

                        laneNameMatch ??= consumer.MessageType;
                    }
                    else if (matchesType)
                    {
                        anyLaneNameMatch = consumer.MessageType;
                    }
                    else
                    {
                        anyLaneNameMatch ??= consumer.MessageType;
                    }
                }

                if (laneNameMatch is not null)
                {
                    return laneNameMatch;
                }

                if (anyLaneNameMatch is not null)
                {
                    return anyLaneNameMatch;
                }
            }

            if (typeName is not null)
            {
                foreach (var consumer in allConsumers)
                {
                    if (_MatchesTypeName(consumer.MessageType, typeName))
                    {
                        return consumer.MessageType;
                    }
                }
            }
        }

        return null;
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
