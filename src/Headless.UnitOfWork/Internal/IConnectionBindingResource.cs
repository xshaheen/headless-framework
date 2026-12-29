// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;

namespace Headless.UnitOfWork.Internal;

/// <summary>
/// Implemented by connection-backed unit-of-work resources so <see cref="DbConnectionUnitOfWorkBinding" /> can stamp
/// the monotonic binding generation before publishing the unit, neutralizing stale handles if a provider (such as
/// Npgsql) later reuses the same <see cref="DbTransaction" /> instance on the same connection.
/// </summary>
internal interface IConnectionBindingResource
{
    void AttachBinding(long generation);
}
