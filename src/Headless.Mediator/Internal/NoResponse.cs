// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Mediator.Internal;

/// <summary>
/// The response type of an <see cref="IRequest"/> inside the pipeline, so that one behavior serves both kinds of request.
/// It is internal: a handler returns a plain <see cref="ValueTask"/>, and so does the sender.
/// </summary>
internal readonly record struct NoResponse;
