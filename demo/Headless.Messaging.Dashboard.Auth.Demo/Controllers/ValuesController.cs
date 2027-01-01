using Headless.Messaging;
using Headless.Primitives;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Demo.Controllers;

[Authorize]
[Route("api/[controller]")]
public sealed class ValuesController(IBus publisher) : Controller
{
    [Route("publish")]
    public async Task<IActionResult> Publish()
    {
        await publisher.PublishAsync(
            Person.Topic,
            new Person { Id = Random.Shared.Next(1, 100), Name = "Bar" },
            new PublishOptions { DeliveryMode = DeliveryMode.Durable }
        );

        return Ok();
    }

    public sealed record Person
    {
        public static readonly SignalTopic<Person> Topic = new("sample.dashboard.auth");

        public int Id { get; set; }
        public required string Name { get; set; }
    }
}

[BusConsumer("dashboard-auth.person")]
public sealed class PersonConsumer(ILogger<PersonConsumer> logger) : IConsume<ValuesController.Person>
{
    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<ValuesController.Person> context,
        CancellationToken cancellationToken
    )
    {
        if (logger.IsEnabled(LogLevel.Information))
        {
            logger.LogInformation(
                "Subscribe Invoked {MessageName} {PersonId} {PersonName}",
                context.MessageName,
                context.Message.Id,
                context.Message.Name
            );
        }

        return ValueTask.FromResult(Result.Success);
    }
}
