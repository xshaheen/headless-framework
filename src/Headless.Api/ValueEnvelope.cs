// Copyright (c) Mahmoud Shaheen. All rights reserved.

#pragma warning disable CA2225 // Named From* methods would only duplicate the public constructor the implicit conversion already calls.
namespace Headless.Primitives;

/// <summary>
/// API response envelope for scalar primitive values (strings, numbers, booleans, etc.).
/// Serializes as <c>{ "data": ... }</c>. Prefer <see cref="DataEnvelope{T}"/> for object/record
/// types; use this type when the wrapped value is a value type or a primitive.
/// </summary>
/// <typeparam name="T">The scalar or value type being wrapped.</typeparam>
/// <param name="Data">The wrapped value.</param>
public sealed record ValueEnvelope<T>(T Data) : IDataEnvelope
{
    object? IDataEnvelope.Data => Data;

    /// <summary>Implicitly wraps <paramref name="operand"/> in a <see cref="ValueEnvelope{T}"/>.</summary>
    public static implicit operator ValueEnvelope<T>(T operand) => new(operand);
}
