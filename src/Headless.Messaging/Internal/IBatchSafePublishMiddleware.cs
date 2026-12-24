// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

/// <summary>
/// Marks framework-owned publish middleware that only rewrites the publish options before it calls the next step and
/// does nothing after it, so an outbox store batch may hold the row it wraps instead of storing it on its own.
/// </summary>
/// <remarks>
/// Internal on purpose: the framework cannot tell whether an app's middleware reads the stored row after the inner
/// publish returns, so app middleware always keeps its publish out of the batch.
/// </remarks>
internal interface IBatchSafePublishMiddleware;
