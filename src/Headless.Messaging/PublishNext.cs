// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging;

/// <summary>The rest of the way from a publish middleware to the publisher: the middleware after it, then the publisher.</summary>
/// <param name="cancellationToken">
/// The token the rest of the pipeline stops on, and what its <c>context.CancellationToken</c> returns. Pass the one the
/// middleware was given, or one linked to it to add a limit such as a timeout.
/// </param>
public delegate ValueTask PublishNext(CancellationToken cancellationToken);
