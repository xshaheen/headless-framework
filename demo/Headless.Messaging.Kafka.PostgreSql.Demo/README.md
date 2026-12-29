# Headless.Messaging.Kafka.PostgreSql.Demo

ASP.NET Core demo for Kafka transport with PostgreSQL messaging storage.

## Shows

- A `CommittedTopic<T>` sent through `unit.Outbox`, and a `SignalTopic<T>` sent through `IQueue`.
- Queue consumer registration with an explicit durable identity.
- Raw PostgreSQL storage through `UsePostgreSql(connectionString)`.
- Kafka transport through `UseKafka(...)`.
- Dashboard registration with `WithNoAuth()`.
- Explicit PostgreSQL and EF commit-coordination registration for raw storage examples.
- Controller endpoints for coordinated publishing patterns.

## Run

```bash
dotnet run --project demo/Headless.Messaging.Kafka.PostgreSql.Demo
```

Run local PostgreSQL and Kafka first. `Program.cs` holds the container command of each. The connection string and Kafka broker address are hard-coded in the demo source.

Then request `/coordinated/ef`. The console prints `Subscriber output message`. `/coordinated/rollback` prints nothing, because the message rolled back with the row.

## Production Note

The raw PostgreSQL storage path needs explicit commit coordination. The dashboard is unauthenticated, and local container values are demo placeholders.
