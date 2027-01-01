// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Api;

/// <summary>Marks a route group whose mapped requests answer with their value in a <see cref="DataEnvelope{T}"/>.</summary>
internal sealed class DataEnvelopeMetadata
{
    public static DataEnvelopeMetadata Instance { get; } = new();

    private DataEnvelopeMetadata() { }

    /// <summary>Whether <paramref name="type"/> already is a response object of its own, such as a page.</summary>
    public static bool IsEnvelope(Type type)
    {
        if (
            typeof(IDataEnvelope).IsAssignableFrom(type)
            || typeof(IIdEnvelope).IsAssignableFrom(type)
            || typeof(IMessageEnvelope).IsAssignableFrom(type)
        )
        {
            return true;
        }

        if (!type.IsGenericType)
        {
            return false;
        }

        var definition = type.GetGenericTypeDefinition();

        return definition == typeof(CollectionEnvelope<>)
            || definition == typeof(OperationsCollectionEnvelope<>)
            || definition == typeof(IndexPage<>)
            || definition == typeof(ContinuationPage<>);
    }
}
