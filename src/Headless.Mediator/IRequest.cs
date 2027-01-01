// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Mediator;

/// <summary>
/// A request that returns no value. Its handler returns <see cref="Result"/>: a success or an <see cref="Error"/>.
/// Declare it as a class or a record class.
/// </summary>
public interface IRequest : IRequest<Result>;

/// <summary>
/// A request that returns a <typeparamref name="TResponse"/>. One <see cref="IRequestHandler{TRequest, TResponse}"/>
/// handles it, and <see cref="ISender.Send{TResponse}(IRequest{TResponse}, CancellationToken)"/> sends it. Declare it as
/// a class or a record class.
/// </summary>
/// <typeparam name="TResponse"><see cref="Result{T}"/>, or <see cref="Result"/> for a request that returns no value.</typeparam>
public interface IRequest<TResponse> : IBaseRequest
    where TResponse : IResultFactory<TResponse>;
