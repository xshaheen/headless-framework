// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator;

/// <summary>
/// A request that returns nothing. One <see cref="IRequestHandler{TRequest}"/> handles it, and
/// <see cref="ISender.Send(IRequest, CancellationToken)"/> sends it. Declare it as a class or a record class.
/// </summary>
[PublicAPI]
public interface IRequest : IBaseRequest;

/// <summary>
/// A request that returns a <typeparamref name="TResponse"/>. One <see cref="IRequestHandler{TRequest, TResponse}"/>
/// handles it, and <see cref="ISender.Send{TResponse}(IRequest{TResponse}, CancellationToken)"/> sends it. Declare it as
/// a class or a record class.
/// </summary>
/// <typeparam name="TResponse">What the handler returns. It may be a value type.</typeparam>
[PublicAPI]
public interface IRequest<TResponse> : IBaseRequest;
