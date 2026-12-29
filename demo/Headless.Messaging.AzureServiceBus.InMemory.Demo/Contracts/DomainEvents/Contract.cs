using Headless.Messaging;

namespace Demo.Contracts.DomainEvents;

public sealed record EntityCreated(Guid Id)
{
    public static readonly SignalTopic<EntityCreated> Topic = new("EntityCreated");
}

public sealed record EntityDeleted(Guid Id)
{
    public static readonly SignalTopic<EntityDeleted> Topic = new("EntityDeleted");
}
