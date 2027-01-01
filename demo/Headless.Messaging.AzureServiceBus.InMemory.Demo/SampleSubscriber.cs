using Headless.Messaging;
using Headless.Primitives;

namespace Demo;

public record SampleMessage(string Content)
{
    public static readonly SignalTopic<SampleMessage> Topic = new("messaging.sample.tests");
}

[BusConsumer("azure-service-bus.sample")]
public sealed class SampleSubscriber : IConsume<SampleMessage>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<SampleMessage> context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Message {context.Message.Content} received");
        return ValueTask.FromResult(Result.Success);
    }
}
