// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.DistributedLocks;

/// <summary>
/// Thrown by <see cref="DatabaseCommand"/> when its connection closed before the command was sent, for example while the
/// command waited for the connection lock. The session is gone, and with it every lock it held, so a release treats this
/// as done; a failure of a command that was sent stays a failure.
/// </summary>
internal sealed class DatabaseConnectionClosedException()
    : InvalidOperationException("The connection closed before the command was sent.");
