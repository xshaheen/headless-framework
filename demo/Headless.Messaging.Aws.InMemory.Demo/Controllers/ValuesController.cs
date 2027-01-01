using Headless.Messaging;
using Headless.Primitives;
using Microsoft.AspNetCore.Mvc;

namespace Demo.Controllers;

[Route("api/[controller]")]
public class ValuesController(IBus producer) : Controller
{
    [Route("~/without/transaction")]
    public async Task<IActionResult> WithoutTransaction()
    {
        await producer.PublishAsync(
            AmazonSqsMessage.Topic,
            new AmazonSqsMessage(DateTime.UtcNow),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable }
        );

        return Ok();
    }
}

public record AmazonSqsMessage(DateTime Value)
{
    public static readonly SignalTopic<AmazonSqsMessage> Topic = new("sample.aws.in-memory");
}

[BusConsumer("aws-demo.sqs-message")]
public sealed class AmazonSqsMessageConsumer : IConsume<AmazonSqsMessage>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<AmazonSqsMessage> context, CancellationToken cancellationToken)
    {
        Console.WriteLine($"Subscriber output message: {context.Message.Value.ToString(CultureInfo.InvariantCulture)}");

        return ValueTask.FromResult(Result.Success);
    }
}
