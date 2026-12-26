// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator;

/// <summary>
/// What every request is, with or without a response. Implement <see cref="IRequest"/> or
/// <see cref="IRequest{TResponse}"/> instead: nothing can send a class that implements only this.
/// </summary>
[PublicAPI]
public interface IBaseRequest;
