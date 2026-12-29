// Copyright (c) Mahmoud Shaheen. All rights reserved.

namespace Headless.Messaging.Internal;

internal interface IConsumeContextAccessor
{
    ConsumeContext? Current { get; set; }

    /// <summary>
    /// Whether the current async flow runs inside an active transactional inbox unit, including a batch consumer
    /// whose <see cref="Current"/> stays <see langword="null"/>.
    /// </summary>
    bool HasActiveTransactionalInboxUnit { get; set; }
}

internal sealed class AsyncLocalConsumeContextAccessor : IConsumeContextAccessor
{
    private readonly AsyncLocal<ConsumeContext?> _current = new();
    private readonly AsyncLocal<bool> _hasActiveTransactionalInboxUnit = new();

    public ConsumeContext? Current
    {
        get => _current.Value;
        set => _current.Value = value;
    }

    public bool HasActiveTransactionalInboxUnit
    {
        get => _hasActiveTransactionalInboxUnit.Value;
        set => _hasActiveTransactionalInboxUnit.Value = value;
    }
}
