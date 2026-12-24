// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.EntityFramework.Testing;

/// <summary>Where a fault-injecting test interceptor throws relative to the operation it intercepts.</summary>
[PublicAPI]
public enum DbFaultPoint
{
    /// <summary>
    /// Throw before the operation reaches the database, so nothing is written. Models a failure to send the
    /// operation.
    /// </summary>
    BeforeExecution = 0,

    /// <summary>
    /// Throw after the database executed the operation, so its writes exist inside the ambient transaction (or are
    /// already durable when there is none). Models a failure whose effects the caller must roll back or tolerate on
    /// retry.
    /// </summary>
    AfterExecution = 1,
}
