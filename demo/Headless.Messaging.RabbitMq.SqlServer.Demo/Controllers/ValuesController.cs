using Dapper;
using Demo.Messages;
using Headless.Messaging;
using Headless.Primitives;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using NameGenerator.Generators;

namespace Demo.Controllers;

[Route("api/[controller]")]
public class ValuesController(IBus producer, IUnitOfWorkFactory unitOfWork) : Controller
{
    [Route("~/control/start")]
    public async Task<IActionResult> Start([FromServices] IBootstrapper bootstrapper)
    {
        await bootstrapper.BootstrapAsync();
        return Ok();
    }

    [Route("~/control/stop")]
    public async Task<IActionResult> Stop([FromServices] IBootstrapper bootstrapper)
    {
        await bootstrapper.DisposeAsync();
        return Ok();
    }

    // Baseline: publish with no surrounding transaction. The message is stored and dispatched immediately, NOT
    // atomic with any database write. IBus takes a signal topic, so this sends a type of its own; the coordinated endpoints
    // below send the committed topic through the unit's outbox.
    [Route("~/without/transaction")]
    public async Task<IActionResult> WithoutTransaction()
    {
        await producer.PublishAsync(
            TestMessage.Topic,
            new TestMessage("Bar"),
            new PublishOptions { DeliveryMode = DeliveryMode.Durable }
        );

        return Ok();
    }

    [Route("~/delay/{delaySeconds:int}")]
    public async Task<IActionResult> Delay(int delaySeconds)
    {
        await producer.PublishAsync(
            TestMessage.Topic,
            new TestMessage("Bar"),
            new PublishOptions { Delay = TimeSpan.FromSeconds(delaySeconds), DeliveryMode = DeliveryMode.Durable }
        );

        return Ok();
    }

    // CAPABILITY 1 — raw ADO (Dapper) unit of work via IUnitOfWorkFactory.RunAsync(connection, …).
    // RunAsync owns begin and commit: it opens the connection's transaction, runs the block, then commits. The
    // publish goes through uow.Outbox so its row joins that same transaction (an IBus publish is autonomous and
    // would survive a rollback), and Dapper needs the live transaction object, exposed as an
    // IRelationalUnitOfWorkResource on uow.Resource.
    [Route("~/coordinated/adonet")]
    public async Task<IActionResult> CoordinatedAdoNet()
    {
        var person = new Person { Name = new RealNameGenerator().Generate(), Age = Random.Shared.Next(10, 99) };
        var ct = HttpContext.RequestAborted;

        await using var connection = new SqlConnection(AppDbContext.ConnectionString);
        await connection.OpenAsync(ct);

        await unitOfWork.RunAsync(
            connection,
            async (uow, token) =>
            {
                var resource = (IRelationalUnitOfWorkResource)uow.Resource!;

                await connection.ExecuteAsync(
                    new CommandDefinition(
                        "INSERT INTO Persons(Name, Age, CreateTime) VALUES(@Name, @Age, GETDATE())",
                        new { person.Name, person.Age },
                        resource.Transaction,
                        cancellationToken: token
                    )
                );

                await uow.Outbox.PublishAsync(Person.Topic, person, cancellationToken: token);
            },
            cancellationToken: ct
        );

        return Ok($"Inserted {person} and published atomically (raw ADO; unit-of-work-owned commit).");
    }

    // CAPABILITY 2 — EF Core unit of work via IUnitOfWorkFactory.RunAsync(db, …).
    // RunAsync runs inside EF's execution strategy (retry-safe): begin (owned) → operation → CompleteAsync
    // (commits, then drains). SaveChanges and the publish commit together; a retried attempt discards its buffer
    // and re-runs cleanly.
    [Route("~/coordinated/ef")]
    public async Task<IActionResult> CoordinatedEntityFramework([FromServices] AppDbContext dbContext)
    {
        var person = await unitOfWork.RunAsync(
            dbContext,
            async (uow, ct) =>
            {
                // Created inside the block, because a retry runs it again: an entity from outside would keep the key the
                // rolled-back attempt gave it.
                var added = new Person { Name = new RealNameGenerator().Generate(), Age = Random.Shared.Next(10, 99) };
                dbContext.Persons.Add(added);
                await dbContext.SaveChangesAsync(ct);

                await uow.Outbox.PublishAsync(Person.Topic, added, cancellationToken: ct);

                return added;
            },
            cancellationToken: HttpContext.RequestAborted
        );

        return Ok($"Inserted {person} and published atomically (EF Core).");
    }

    // CAPABILITY 3 — rollback discards the publish (the core invariant).
    // The INSERT and the publish are buffered, then the operation throws. The transaction rolls back, so the row is
    // never persisted AND the message is never dispatched — no half-completed unit of work.
    [Route("~/coordinated/rollback")]
    public async Task<IActionResult> CoordinatedRollback([FromServices] AppDbContext dbContext)
    {
        try
        {
            await unitOfWork.RunAsync(
                dbContext,
                async (uow, ct) =>
                {
                    var person = new Person
                    {
                        Name = new RealNameGenerator().Generate(),
                        Age = Random.Shared.Next(10, 99),
                    };
                    dbContext.Persons.Add(person);
                    await dbContext.SaveChangesAsync(ct);

                    await uow.Outbox.PublishAsync(Person.Topic, person, cancellationToken: ct);

                    throw new InvalidOperationException("Simulated failure after the buffered publish.");
                },
                cancellationToken: HttpContext.RequestAborted
            );
        }
        catch (InvalidOperationException)
        {
            return Ok("Transaction rolled back: neither the row nor the message survived (discard-on-rollback).");
        }

        return Ok();
    }

    // CAPABILITY 4 — delayed publish inside a unit of work.
    // The delayed message is still bound to the commit: it is only scheduled if the transaction commits.
    [Route("~/coordinated/delay/{delaySeconds:int}")]
    public async Task<IActionResult> CoordinatedDelay(int delaySeconds, [FromServices] AppDbContext dbContext)
    {
        var person = await unitOfWork.RunAsync(
            dbContext,
            async (uow, ct) =>
            {
                var added = new Person { Name = new RealNameGenerator().Generate(), Age = Random.Shared.Next(10, 99) };
                dbContext.Persons.Add(added);
                await dbContext.SaveChangesAsync(ct);

                await uow.Outbox.PublishAsync(
                    Person.Topic,
                    added,
                    new OutboxOptions { Delay = TimeSpan.FromSeconds(delaySeconds) },
                    ct
                );

                return added;
            },
            cancellationToken: HttpContext.RequestAborted
        );

        return Ok(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Inserted {person}; delayed publish ({delaySeconds}s) bound to the commit."
            )
        );
    }
}

[BusConsumer("rabbitmq-sqlserver.person")]
public sealed class PersonConsumer : IConsume<Person>
{
    public ValueTask<Result> ConsumeAsync(ConsumeContext<Person> context, CancellationToken cancellationToken)
    {
        Console.WriteLine(
            string.Create(
                CultureInfo.InvariantCulture,
                $"{DateTime.UtcNow} Subscriber invoked, Info: {context.Message}"
            )
        );
        return ValueTask.FromResult(Result.Success);
    }
}
