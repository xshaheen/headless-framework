// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework;

/// <summary>One lifecycle event of one entity type.</summary>
/// <param name="PayloadType">The type a handler of the event names.</param>
/// <param name="Create">Creates the payload for an entity.</param>
internal sealed record EntityLifecycleEvent(Type PayloadType, Func<object, object> Create);
