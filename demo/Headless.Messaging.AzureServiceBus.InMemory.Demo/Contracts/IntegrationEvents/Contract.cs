using Headless.Messaging;

namespace Demo.Contracts.IntegrationEvents;

public sealed record EntityCreatedForIntegration(Guid Id)
{
    public static readonly SignalTopic<EntityCreatedForIntegration> Topic = new(
        "EntityCreatedForIntegration",
        consumedElsewhere: true
    );
}

public sealed record EntityDeletedForIntegration(Guid Id)
{
    public static readonly SignalTopic<EntityDeletedForIntegration> Topic = new(
        "EntityDeletedForIntegration",
        consumedElsewhere: true
    );
}
