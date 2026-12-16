// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Messaging;

/// <summary>The message declarations of one host, folded into the contracts, restrictions, and names they establish.</summary>
/// <param name="Contracts">One contract per declared message type, in first-declaration order.</param>
/// <param name="Routes">The allowed route each contract contributes.</param>
/// <param name="NameMappings">The raw name mappings, in declaration order.</param>
/// <param name="Restrictions">The single lane each restricted message type is allowed to use on this host.</param>
internal sealed record MessageDeclarationFold(
    IReadOnlyList<MessageContract> Contracts,
    IReadOnlyList<MessageRegistration> Routes,
    IReadOnlyList<MessageNameMappingDeclaration> NameMappings,
    IReadOnlyDictionary<Type, MessageLane> Restrictions
)
{
    /// <summary>
    /// Folds every declaration in registration order. A contract contributes its route on both lanes unless this host
    /// restricts it to one lane; identical duplicate declarations and restrictions merge in any order, while
    /// conflicting declarations, conflicting restrictions, or restrictions with no explicit contract fail.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Two contract declarations or two lane restrictions for one message type differ, or a lane restriction targets a
    /// message type with no explicit <c>Message&lt;T&gt;</c> declaration.
    /// </exception>
    public static MessageDeclarationFold Create(IEnumerable<MessageDeclaration> declarations)
    {
        var contracts = new List<MessageContract>();
        var nameMappings = new List<MessageNameMappingDeclaration>();
        var restrictions = new Dictionary<Type, MessageLane>();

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
                    _AddRestriction(restrictions, restriction);
                    break;
                default:
                    throw new InvalidOperationException(
                        $"Unknown message declaration {declaration.GetType().FullName ?? declaration.GetType().Name}."
                    );
            }
        }

        if (restrictions.Count != 0)
        {
            var declaredTypes = new HashSet<Type>(contracts.Select(static contract => contract.MessageType));
            foreach (var (messageType, allowedLane) in restrictions)
            {
                if (!declaredTypes.Contains(messageType))
                {
                    throw new InvalidOperationException(
                        $"Message type {messageType.FullName ?? messageType.Name} is restricted to lane {allowedLane}, "
                            + $"but no explicit Message<{messageType.Name}>(...) contract was declared on this host. "
                            + $"Declare Message<{messageType.Name}>(...) with ConfigureMessaging, or remove the lane restriction."
                    );
                }
            }
        }

        // The contract belongs to the message schema, not to a lane, so it names the message on both lanes unless this
        // host restricts it to one.
        var routes = new List<MessageRegistration>(contracts.Count * 2);
        foreach (var contract in contracts)
        {
            if (restrictions.TryGetValue(contract.MessageType, out var allowedLane))
            {
                routes.Add(contract.ToRegistration(allowedLane));
            }
            else
            {
                routes.Add(contract.ToRegistration(MessageLane.Bus));
                routes.Add(contract.ToRegistration(MessageLane.Queue));
            }
        }

        return new MessageDeclarationFold(contracts, routes.ToArray(), nameMappings, restrictions.AsReadOnly());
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
        var existing = contracts.Find(existing => existing.MessageType == contract.MessageType);

        if (existing is null)
        {
            contracts.Add(contract);
            return;
        }

        if (existing.IsSameDeclarationAs(contract))
        {
            return;
        }

        throw new InvalidOperationException(
            $"Message type {contract.MessageType.FullName ?? contract.MessageType.Name} has conflicting contract "
                + $"declarations: {existing.Describe()} and {contract.Describe()}. A message has one contract for "
                + "both lanes; declare it once, or make every declaration identical."
        );
    }
}

/// <summary>One <c>WithMessageNameMapping&lt;T&gt;(name)</c> call: a raw name for the type on both lanes.</summary>
/// <param name="MessageType">The message type.</param>
/// <param name="Name">The raw logical message name.</param>
internal sealed record MessageNameMappingDeclaration(Type MessageType, string Name) : MessageDeclaration(MessageType);
