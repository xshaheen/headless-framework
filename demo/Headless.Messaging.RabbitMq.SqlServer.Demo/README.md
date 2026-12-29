# Headless.Messaging.RabbitMq.SqlServer.Demo

ASP.NET Core demo for RabbitMQ transport with SQL Server messaging storage.

## Shows

- A `CommittedTopic<T>` sent through `unit.Outbox`, and a `SignalTopic<T>` sent through `IBus`.
- EF Core messaging storage through `UseSqlServerEntityFramework<AppDbContext>()`.
- RabbitMQ transport through `UseRabbitMq(...)`.
- Dashboard registration with `WithNoAuth()`.
- EF-backed transactional outbox behavior.
- Raw ADO coordination for the `/coordinated/adonet` path.
- Delayed publish and rollback examples in controllers.

## Run

Start SQL Server and RabbitMQ first. `appsettings.json` names the RabbitMQ user that the second command creates, because the options refuse the broker's `guest` account:

```bash
docker run -d --name sql-demo -p 1433:1433 -e ACCEPT_EULA=Y -e 'MSSQL_SA_PASSWORD=yourStrong(!)Password' mcr.microsoft.com/mssql/server:2022-latest
docker run -d --name rabbitmq-demo -p 5672:5672 -e RABBITMQ_DEFAULT_USER=demo -e RABBITMQ_DEFAULT_PASS=demo-only rabbitmq:4
dotnet run --project demo/Headless.Messaging.RabbitMq.SqlServer.Demo
```

Then request `/coordinated/ef`. The console prints `Subscriber invoked` with the inserted person. `/coordinated/rollback` prints nothing, because the message rolled back with the row.

## Production Note

The EF storage path enables transactional outbox wiring by default. The dashboard is unauthenticated, and local connection strings are demo placeholders.
