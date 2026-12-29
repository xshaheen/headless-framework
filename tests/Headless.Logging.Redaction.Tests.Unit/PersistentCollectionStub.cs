// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace NHibernate.Collection;

// Matches the full interface name WalkLeaves recognizes without referencing NHibernate.
internal interface IPersistentCollection
{
    bool WasInitialized { get; }
}
