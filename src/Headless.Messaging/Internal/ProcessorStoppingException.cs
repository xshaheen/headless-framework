// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

/// <summary>
/// A processor's shutdown refused its start or cut it off. The bootstrapper tells it apart from a start failure, so a
/// host stopped while it starts does not fail.
/// </summary>
internal sealed class ProcessorStoppingException(string message, Exception? innerException = null)
    : InvalidOperationException(message, innerException);
