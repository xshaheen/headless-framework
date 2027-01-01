// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Api;

/// <summary>
/// The mediator request that an endpoint mapped with <c>MapPost&lt;TRequest&gt;</c> or a sibling sends. Those endpoints
/// share their handlers, so the API document names the operation after the request instead.
/// </summary>
internal sealed record RequestNameMetadata(string Name);
