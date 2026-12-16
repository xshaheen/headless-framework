// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>The message declarations of one host, folded into the contracts, effective single-lane policies, and names they establish.</summary>
/// <param name="Contracts">One contract per declared message type, in first-declaration order.</param>
/// <param name="Routes">The allowed route each contract contributes.</param>
/// <param name="NameMappings">The raw name mappings, in declaration order.</param>
/// <param name="Restrictions">
/// The single allowed lane for every message type limited to one lane on this host, either by its declared
/// <see cref="MessageLanes"/> or by a host-local <c>RestrictTo&lt;T&gt;</c> narrowing.
/// </param>
internal sealed record MessageDeclarationFold(
    IReadOnlyList<MessageContract> Contracts,
    IReadOnlyList<MessageRegistration> Routes,
    IReadOnlyList<MessageNameMappingDeclaration> NameMappings,
    IReadOnlyDictionary<Type, MessageLane> Restrictions
)
{
    /// <summary>
    /// Folds every declaration in registration order. A contract contributes routes only for its allowed lanes,
    /// narrowed by any host-local <c>RestrictTo&lt;T&gt;</c>; identical duplicate declarations and restrictions merge
    /// in any order, while conflicting declarations, conflicting or switching restrictions, or restrictions with no
    /// explicit contract fail.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Two contract declarations or two lane restrictions for one message type differ, a lane restriction targets a
    /// message type with no explicit <c>Message&lt;T&gt;</c> declaration, or a restriction attempts to switch a
    /// single-lane contract to the other lane.
    /// </exception>
    public static MessageDeclarationFold Create(IEnumerable<MessageDeclaration> declarations)
    {
        var contracts = new List<MessageContract>();
        var nameMappings = new List<MessageNameMappingDeclaration>();
        var hostRestrictions = new Dictionary<Type, MessageLane>();

        foreach (var declaration in declarations)
        {
            switch (declaration)
            {
                case MessageContract contract:
                    _AddContract(contracts, contract);
                    break;
                case MessageNameMappingDeclaration mapping:
                    nameMappings.Add(mapping);
                    break;
                case MessageLaneRestrictionDeclaration restriction:
                    _AddRestriction(hostRestrictions, restriction);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown message declaration {declaration.GetType().FullName ?? declaration.GetType().Name}."
                    );
            }
        }

        if (hostRestrictions.Count != 0)
        {
            var contractsByType = new Dictionary<Type, MessageContract>(contracts.Count);
            foreach (var contract in contracts)
            {
                contractsByType.Add(contract.MessageType, contract);
            }

            foreach (var (messageType, restrictedLane) in hostRestrictions)
            {
                if (!contractsByType.TryGetValue(messageType, out var contract))
                {
                    throw new InvalidOperationException(
                        $"Message type {messageType.FullName ?? messageType.Name} is restricted to lane {restrictedLane}, "
                            + $"but no explicit Message<{messageType.Name}>(...) contract was declared on this host. "
                            + $"Declare Message<{messageType.Name}>(...) with ConfigureMessaging, or remove the lane restriction."
                    );
                }

                if (_TryGetSingleLane(contract.Lanes, out var declaredLane) && declaredLane != restrictedLane)
                {
                    throw new InvalidOperationException(
                        $"Message type {messageType.FullName ?? messageType.Name} declares MessageLanes.{contract.Lanes}, "
                            + $"so RestrictTo<{messageType.Name}>(MessageLane.{restrictedLane}) cannot switch it to lane "
                            + $"{restrictedLane}. RestrictTo<T> can only narrow a MessageLanes.Both contract or repeat "
                            + $"its declared single lane ({declaredLane})."
                    );
                }
            }
        }

        // Fold inline single-lane declarations and host-local RestrictTo<T> narrowings into one policy so both follow
        // identical registration, capability, topology, manifest, and runtime guards.
        var effectiveRestrictions = new Dictionary<Type, MessageLane>(hostRestrictions);
        var routes = new List<MessageRegistration>(contracts.Count * 2);
        for (var index = 0; index < contracts.Count; index++)
        {
            var contract = contracts[index];

            // A host-local RestrictTo<T> explicitly requires that lane on this host, so an optional announcement
            // declaration is upgraded to required.
            if (contract.IsOptional && hostRestrictions.ContainsKey(contract.MessageType))
            {
                contract = contract with { IsOptional = false };
                contracts[index] = contract;
            }

            if (_TryGetSingleLane(contract.Lanes, out var declaredLane))
            {
                effectiveRestrictions[contract.MessageType] = declaredLane;
                routes.Add(contract.ToRegistration(declaredLane));
            }
            else if (hostRestrictions.TryGetValue(contract.MessageType, out var allowedLane))
            {
                routes.Add(contract.ToRegistration(allowedLane));
            }
            else
            {
                routes.Add(contract.ToRegistration(MessageLane.Bus));
                routes.Add(contract.ToRegistration(MessageLane.Queue));
            }
        }

        return new MessageDeclarationFold(
            contracts,
            routes.ToArray(),
            nameMappings,
            effectiveRestrictions.AsReadOnly()
        );
    }

    private static bool _TryGetSingleLane(MessageLanes lanes, out MessageLane lane)
    {
        switch (lanes)
        {
            case MessageLanes.Bus:
                lane = MessageLane.Bus;
                return true;
            case MessageLanes.Queue:
                lane = MessageLane.Queue;
                return true;
            case MessageLanes.Both:
                lane = default;
                return false;
            default:
                throw new InvalidOperationException($"Unsupported message lanes value '{lanes}'.");
        }
    }

    private static void _AddRestriction(
        Dictionary<Type, MessageLane> restrictions,
        MessageLaneRestrictionDeclaration restriction
    )
    {
        Argument.IsInEnum(restriction.AllowedLane);

        if (!restrictions.TryGetValue(restriction.MessageType, out var existing))
        {
            restrictions.Add(restriction.MessageType, restriction.AllowedLane);
            return;
        }

        if (existing == restriction.AllowedLane)
        {
            return;
        }

        throw new InvalidOperationException(
            $"Message type {restriction.MessageType.FullName ?? restriction.MessageType.Name} has conflicting lane "
                + $"restrictions: {existing} and {restriction.AllowedLane}. Restrict a message contract to one lane "
                + "per host, or remove the conflicting restriction."
        );
    }

    private static void _AddContract(List<MessageContract> contracts, MessageContract contract)
    {
        Argument.IsInEnum(contract.Lanes);

        var index = contracts.FindIndex(existing => existing.MessageType == contract.MessageType);

        if (index < 0)
        {
            contracts.Add(contract);
            return;
        }

        var existing = contracts[index];

        if (existing.IsSameDeclarationAs(contract))
        {
            // An explicit declaration always wins over an optional framework announcement, in either registration order.
            if (existing.IsOptional && !contract.IsOptional)
            {
                contracts[index] = existing with { IsOptional = false };
            }

            return;
        }

        throw new InvalidOperationException(
            $"Message type {contract.MessageType.FullName ?? contract.MessageType.Name} has conflicting contract "
                + $"declarations: {existing.Describe()} and {contract.Describe()}. Declare it once, or make every "
                + "declaration identical."
        );
    }
}

/// <summary>One <c>WithMessageNameMapping&lt;T&gt;(name)</c> call: a raw name for the type on both lanes.</summary>
/// <param name="MessageType">The message type.</param>
/// <param name="Name">The raw logical message name.</param>
internal sealed record MessageNameMappingDeclaration(Type MessageType, string Name) : MessageDeclaration(MessageType);
