using Headless.Messaging;
using Headless.Primitives;
using Microsoft.AspNetCore.Mvc;

namespace Demo.Controllers;

[ApiController]
[Route("[controller]/[action]")]
public class HomeController(IQueue publisher) : ControllerBase
{
    [HttpGet]
    public async Task Publish([FromQuery] string name = "James")
    {
        await publisher.EnqueueAsync(
            Person.Topic,
            new Person { Age = 11, Name = name },
            new QueueOptions { DeliveryMode = DeliveryMode.Durable }
        );
    }
}

public class Person
{
    public static readonly SignalTopic<Person> Topic = new("test-message");

    public required string Name { get; set; }

    public int Age { get; set; }

    public override string ToString()
    {
        return "Name:" + Name + ", Age:" + Age;
    }
}

[QueueConsumer("redis-sqlserver.person")]
public sealed class PersonConsumer(ILogger<PersonConsumer> logger) : IConsume<Person>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<Person> context, CancellationToken cancellationToken)
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "{MessageName} subscribed with value --> Name:{Name}, Age:{Age}",
                context.MessageName,
                context.Message.Name,
                context.Message.Age
            );
        }

        return ValueTask.FromResult(Result.Success);
    }
}
