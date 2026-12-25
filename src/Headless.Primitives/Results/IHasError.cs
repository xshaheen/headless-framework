// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Primitives;

/// <summary>
/// An exception that carries an <see cref="Error"/> but keeps a base class of its own, such as a feature's family base.
/// </summary>
/// <remarks>
/// The API exception handler answers every exception that implements it, <see cref="ErrorException"/> included, the way
/// it answers the same error when an endpoint returns it. Derive from <see cref="ErrorException"/> or one of its kinds
/// when the base class is free.
/// </remarks>
[PublicAPI]
public interface IHasError
{
    /// <summary>The error the exception carries.</summary>
    Error Error { get; }
}
