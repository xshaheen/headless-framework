using Demo;
using Demo.Contracts.DomainEvents;
using Demo.Contracts.IntegrationEvents;
using Headless.Dashboard;
using Headless.Hosting;
using Headless.Messaging;
using Headless.Messaging.Dashboard;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddLogging(l => l.AddConsole());

builder.Services.ConfigureMessaging(messaging =>
    messaging.Message<SampleMessage>("messaging.sample.tests", MessageLanes.Bus)
);

builder.Services.AddHeadlessMessaging(setup =>
{
    setup.AddModule<Headless.Messaging.AzureServiceBus.InMemory.Demo.MessagingModule>();
    setup.Options.MinimumInboxGuarantee = InboxGuarantee.ProcessLocal;
    setup.UseInMemoryStorage();
    setup.UseAzureServiceBus(asb =>
    {
        asb.ConnectionString = builder.Configuration.GetConnectionString("AzureServiceBus")!;
        asb.CustomHeadersBuilder = (message, serviceProvider) =>
        {
            return
            [
                new(Headers.MessageId, Guid.NewGuid().ToString("D")),
                new(Headers.MessageName, message.Subject),
                new("IsFromSampleProject", "'true'"),
            ];
        };
        asb.SqlFilters.Add(new("IsFromSampleProjectFilter", "IsFromSampleProject = 'true'"));

        asb.ConfigureCustomProducer<EntityCreatedForIntegration>(cfg =>
            cfg.UseTopic("entity-created").WithSubscription()
        );
        asb.ConfigureCustomProducer<EntityDeletedForIntegration>(cfg =>
            cfg.UseTopic("entity-deleted").WithSubscription()
        );
    });
});

// The host start only verifies its topics, subscriptions, and queues, so this demo creates them as it starts; a deployed
// app runs `dotnet <app>.dll resources provision` instead.
builder.Services.AddDeployStepsOnStartup();

// The Messaging module of the Headless dashboard, at /headless/messaging. No auth: a local demo only.
builder.Services.AddHeadlessDashboard(dashboard => dashboard.WithNoAuth().AddMessaging());

var app = builder.Build();

app.MapGet(
    "/entity-created-for-integration",
    async (IBus publisher) =>
    {
        var message = new EntityCreatedForIntegration(Guid.NewGuid());
        await publisher.PublishAsync(
            message,
            new PublishOptions
            {
                MessageName = nameof(EntityCreatedForIntegration),
                DeliveryMode = DeliveryMode.Durable,
            }
        );
    }
);

app.MapGet(
    "/entity-deleted-for-integration",
    async (IBus publisher) =>
    {
        var message = new EntityDeletedForIntegration(Guid.NewGuid());
        await publisher.PublishAsync(
            message,
            new PublishOptions
            {
                MessageName = nameof(EntityDeletedForIntegration),
                DeliveryMode = DeliveryMode.Durable,
            }
        );
    }
);

app.MapGet(
    "/entity-created",
    async (IBus publisher) =>
    {
        var message = new EntityCreated(Guid.NewGuid());
        await publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = nameof(EntityCreated), DeliveryMode = DeliveryMode.Durable }
        );
    }
);

app.MapGet(
    "/entity-deleted",
    async (IBus publisher) =>
    {
        var message = new EntityDeleted(Guid.NewGuid());
        await publisher.PublishAsync(
            message,
            new PublishOptions { MessageName = nameof(EntityDeleted), DeliveryMode = DeliveryMode.Durable }
        );
    }
);

app.MapHeadlessDashboard();

await app.RunAsync();
