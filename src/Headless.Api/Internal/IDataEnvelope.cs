// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// Reads the single value a response envelope wraps without knowing its type argument, so response-shaping code such
/// as the entity-tag writer can see through <see cref="DataEnvelope{T}"/>, <see cref="ValueEnvelope{T}"/>, and
/// <see cref="OperationsDataEnvelope{T}"/>.
/// </summary>
internal interface IDataEnvelope
{
    /// <summary>Gets the wrapped value.</summary>
    object? Data { get; }
}
