// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Primitives;

namespace Headless.Messaging;

/// <summary>
/// The rest of the way from a consume or batch middleware to the handler: the middleware after it, then the handler.
/// </summary>
/// <param name="cancellationToken">
/// The token the rest of the pipeline stops on, and what its <c>context.CancellationToken</c> returns. Pass the one the
/// middleware was given, or one linked to it to add a limit such as a timeout.
/// </param>
/// <returns>The outcome of the rest of the pipeline.</returns>
public delegate ValueTask<Result> ConsumeNext(CancellationToken cancellationToken);
