// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Persistence;

/// <summary>
/// An earlier unfinished received row of the same version, consumer, and key that a sequential consumer must wait for,
/// as <see cref="IDataStorage.GetSequenceBlockAsync"/> reports it.
/// </summary>
/// <param name="Wait">
/// How long until the blocking row is next due for retry pickup on the store's clock, or <see cref="TimeSpan.Zero"/>
/// when it is queued, running, or already due.
/// </param>
public readonly record struct SequenceBlock(TimeSpan Wait);
