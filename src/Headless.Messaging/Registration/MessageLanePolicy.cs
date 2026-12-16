// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>
/// Immutable per-host snapshot of declared lane restrictions, frozen with <see cref="ConsumerRegistry"/> so
/// registration validation, startup collision checks, and runtime intent guards all consult one source of truth.
/// </summary>
internal sealed class MessageLanePolicy
{
    public static MessageLanePolicy Empty { get; } =
        new(
            FrozenDictionary<Type, MessageLane>.Empty,
            FrozenDictionary<string, MessageLaneRestriction>.Empty,
            FrozenDictionary<string, MessageLaneRestriction>.Empty,
            []
        );

    private readonly FrozenDictionary<Type, MessageLane> _allowedLaneByType;
    private readonly FrozenDictionary<string, MessageLaneRestriction> _excludedBusNames;
    private readonly FrozenDictionary<string, MessageLaneRestriction> _excludedQueueNames;

    private MessageLanePolicy(
        FrozenDictionary<Type, MessageLane> allowedLaneByType,
        FrozenDictionary<string, MessageLaneRestriction> excludedBusNames,
        FrozenDictionary<string, MessageLaneRestriction> excludedQueueNames,
        IReadOnlyList<MessageLaneRestriction> excludedRoutes
    )
    {
        _allowedLaneByType = allowedLaneByType;
        _excludedBusNames = excludedBusNames;
        _excludedQueueNames = excludedQueueNames;
        ExcludedRoutes = excludedRoutes;
    }

    public bool IsEmpty => _allowedLaneByType.Count == 0;

    /// <summary>Every excluded route reservation of this host's restricted contracts.</summary>
    public IReadOnlyList<MessageLaneRestriction> ExcludedRoutes { get; }

    public static MessageLanePolicy Create(MessageDeclarationFold declarations, MessagingOptions options)
    {
        Argument.IsNotNull(declarations);
        Argument.IsNotNull(options);

        if (declarations.Restrictions.Count == 0)
        {
            return Empty;
        }

        var allowedLaneByType = declarations.Restrictions.ToFrozenDictionary();
        var excludedBusNames = new Dictionary<string, MessageLaneRestriction>(StringComparer.OrdinalIgnoreCase);
        var excludedQueueNames = new Dictionary<string, MessageLaneRestriction>(StringComparer.OrdinalIgnoreCase);
        var excludedRoutes = new List<MessageLaneRestriction>(declarations.Restrictions.Count);

        foreach (var contract in declarations.Contracts)
        {
            if (!allowedLaneByType.TryGetValue(contract.MessageType, out var allowedLane))
            {
                continue;
            }

            var excludedLane = allowedLane == MessageLane.Bus ? MessageLane.Queue : MessageLane.Bus;
            var effectiveName = options.ApplyMessageNamePrefix(contract.Name);
            var restriction = new MessageLaneRestriction(
                contract.MessageType,
                effectiveName,
                allowedLane,
                excludedLane
            );

            excludedRoutes.Add(restriction);

            var target = excludedLane == MessageLane.Bus ? excludedBusNames : excludedQueueNames;
            // Two contracts sharing one name are reported with both types by startup collision validation.
            target.TryAdd(effectiveName, restriction);
        }

        return new MessageLanePolicy(
            allowedLaneByType,
            excludedBusNames.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            excludedQueueNames.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase),
            excludedRoutes.AsReadOnly()
        );
    }

    public bool TryGetAllowedLane(Type messageType, out MessageLane allowedLane)
    {
        Argument.IsNotNull(messageType);
        return _allowedLaneByType.TryGetValue(messageType, out allowedLane);
    }

    public bool IsLaneAllowed(Type messageType, MessageLane lane)
    {
        Argument.IsNotNull(messageType);
        return !_allowedLaneByType.TryGetValue(messageType, out var allowedLane) || allowedLane == lane;
    }

    public bool TryGetExcludedNameOwner(
        MessageLane lane,
        string effectiveMessageName,
        [NotNullWhen(true)] out MessageLaneRestriction? restriction
    )
    {
        if (IsEmpty || string.IsNullOrWhiteSpace(effectiveMessageName))
        {
            restriction = null;
            return false;
        }

        return lane switch
        {
            MessageLane.Bus => _excludedBusNames.TryGetValue(effectiveMessageName, out restriction),
            MessageLane.Queue => _excludedQueueNames.TryGetValue(effectiveMessageName, out restriction),
            _ => _Miss(out restriction),
        };
    }

    public void EnsureTypeAllowed(Type messageType, MessageLane lane, string operation)
    {
        if (IsEmpty)
        {
            return;
        }

        if (_allowedLaneByType.TryGetValue(messageType, out var allowedLane) && allowedLane != lane)
        {
            throw new InvalidOperationException(
                $"Cannot {operation} message type {messageType.FullName ?? messageType.Name} on lane {lane} because "
                    + $"this host restricts it to lane {allowedLane}. Use lane {allowedLane}, or remove the lane restriction."
            );
        }
    }

    public void EnsureMessageNameAllowed(string effectiveMessageName, MessageLane lane, string operation)
    {
        if (TryGetExcludedNameOwner(lane, effectiveMessageName, out var restriction))
        {
            throw new InvalidOperationException(
                $"Cannot {operation} message name '{effectiveMessageName}' on lane {lane} because message type "
                    + $"{restriction.MessageType.FullName ?? restriction.MessageType.Name} is restricted to lane "
                    + $"{restriction.AllowedLane} on this host. Use lane {restriction.AllowedLane}, choose a different "
                    + "message name, or remove the lane restriction."
            );
        }
    }

    public void EnsureAllowed(Type messageType, string? effectiveMessageName, MessageLane lane, string operation)
    {
        if (IsEmpty)
        {
            return;
        }

        EnsureTypeAllowed(messageType, lane, operation);

        if (effectiveMessageName is not null)
        {
            EnsureMessageNameAllowed(effectiveMessageName, lane, operation);
        }
    }

    private static bool _Miss(out MessageLaneRestriction? restriction)
    {
        restriction = null;
        return false;
    }
}

/// <summary>One excluded lane reserved by a host-restricted message contract.</summary>
/// <param name="MessageType">The restricted message type.</param>
/// <param name="EffectiveMessageName">The contract's effective logical name, with any host prefix applied.</param>
/// <param name="AllowedLane">The single lane the contract may use on this host.</param>
/// <param name="ExcludedLane">The lane excluded on this host.</param>
internal sealed record MessageLaneRestriction(
    Type MessageType,
    string EffectiveMessageName,
    MessageLane AllowedLane,
    MessageLane ExcludedLane
);
