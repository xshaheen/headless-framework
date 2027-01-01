// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// The mediator request a <c>Map*Request</c> endpoint sends. Every one of those endpoints shares a handler, so the API
/// document names the operation after the request instead.
/// </summary>
internal sealed record RequestNameMetadata(string Name);
