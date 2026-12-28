// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using Amazon.Runtime;
using Headless.Messaging;
using Headless.Messaging.Aws;
using Headless.UnitOfWork;
using Npgsql;

namespace Tests;

[Collection("AwsPostgreSql")]
public sealed class AwsPostgreSqlMessagingIntegrationTests(AwsPostgreSqlFixture fixture) : MessagingIntegrationTestsBase
{
    private readonly string _prefix = $"stack-{Guid.NewGuid():N}"[..18];

    // A Bus subscription queue is named after its consumer identity, which is the same in every test, so a message one
    // test leaves on its queue, delivered late or still invisible when its host stopped, would reach the next test's
    // host. LocalStack keeps a separate account, with its own queues and topics, for each 12-digit access key, so each
    // test gets queues no other test reads.
    private readonly string _accountId = string.Create(
        CultureInfo.InvariantCulture,
        $"{RandomNumberGenerator.GetInt32(100_000, 1_000_000)}{RandomNumberGenerator.GetInt32(0, 1_000_000):D6}"
    );

    // A fresh account's first sends take LocalStack longer than the 3s publish timeout the short lease requires, and
    // each send it cuts off waits out a retry back-off: the scenario ran 54s on the short lease against 44s on the
    // harness's own.
    protected override bool RestartScenarioUsesShortLease => false;

    public override async ValueTask InitializeAsync()
    {
        await fixture.ResetAsync();
        await base.InitializeAsync();
        await EnsureTestSubscriberReadyAsync(timeout: TimeSpan.FromSeconds(60));
    }

    protected override void ConfigureTransport(MessagingSetupBuilder setup)
    {
        setup.UseAws(aws =>
        {
            aws.Region = "us-east-1";
            aws.SnsServiceUrl = fixture.LocalStackConnectionString;
            aws.SqsServiceUrl = fixture.LocalStackConnectionString;
            aws.Credentials = new BasicAWSCredentials(_accountId, "test");
            aws.ReceiveWaitTime = TimeSpan.FromSeconds(1);
        });
    }

    protected override void ConfigureStorage(MessagingSetupBuilder setup)
    {
        setup.UsePostgreSql(fixture.StorageConnectionString);
    }

    protected override void ConfigureMessaging(MessagingSetupBuilder setup)
    {
        setup.Options.MessageNamePrefix = _prefix;
        setup.Options.RetryProcessor.BaseInterval = TimeSpan.FromSeconds(1);
    }

    protected override DbConnection CreateStorageConnection() => new NpgsqlConnection(fixture.StorageConnectionString);

    protected override Task RunUnitOfWorkAsync(
        IUnitOfWorkFactory factory,
        DbConnection connection,
        Func<IUnitOfWork, Task> operation,
        CancellationToken cancellationToken
    ) => factory.RunAsync((NpgsqlConnection)connection, (unit, _) => operation(unit), cancellationToken);

    protected override Task InterruptBrokerAsync(CancellationToken cancellationToken) =>
        fixture.PauseBrokerAsync(cancellationToken);

    protected override Task RestoreBrokerAsync(CancellationToken cancellationToken) =>
        fixture.UnpauseBrokerAsync(cancellationToken);

    // The typed-null and headers-only callback scenarios are left out: their callback has an empty body, and Amazon SNS
    // rejects an empty message body at the protocol boundary.

    [Fact]
    public override Task should_publish_and_consume_message_end_to_end()
    {
        return base.should_publish_and_consume_message_end_to_end();
    }

    [Fact]
    public override Task should_invoke_consumer_handler_on_message()
    {
        return base.should_invoke_consumer_handler_on_message();
    }

    [Fact]
    public override Task should_store_received_message_in_storage()
    {
        return base.should_store_received_message_in_storage();
    }

    [Fact]
    public override Task should_handle_consumer_exception()
    {
        return base.should_handle_consumer_exception();
    }

    [Fact]
    public override Task should_process_multiple_messages_concurrently()
    {
        return base.should_process_multiple_messages_concurrently();
    }

    [Fact]
    public override Task should_retry_failed_message()
    {
        return base.should_retry_failed_message();
    }

    [Fact]
    public override Task should_complete_message_lifecycle()
    {
        return base.should_complete_message_lifecycle();
    }

    [Fact]
    public override Task should_publish_message_with_headers()
    {
        return base.should_publish_message_with_headers();
    }

    [Fact]
    public override Task should_publish_delayed_message()
    {
        return base.should_publish_delayed_message();
    }

    [Fact]
    public override Task should_publish_callback_response_for_bus_request()
    {
        return base.should_publish_callback_response_for_bus_request();
    }

    [Fact]
    public override Task should_publish_callback_response_for_queue_request()
    {
        return base.should_publish_callback_response_for_queue_request();
    }

    [Fact]
    public override Task should_rewrite_callback_when_response_is_set()
    {
        return base.should_rewrite_callback_when_response_is_set();
    }

    [Fact]
    public override Task should_remove_callback_even_when_response_is_set()
    {
        return base.should_remove_callback_even_when_response_is_set();
    }

    [Fact]
    public override Task should_drop_set_response_when_callback_name_is_absent()
    {
        return base.should_drop_set_response_when_callback_name_is_absent();
    }

    [Fact]
    public override Task should_publish_one_callback_response_per_fanout_subscriber()
    {
        return base.should_publish_one_callback_response_per_fanout_subscriber();
    }

    [Fact]
    public override Task should_isolate_callback_controls_between_fanout_subscribers()
    {
        return base.should_isolate_callback_controls_between_fanout_subscribers();
    }

    [Fact]
    public override Task should_chain_callback_when_response_sets_next_callback_header()
    {
        return base.should_chain_callback_when_response_sets_next_callback_header();
    }

    [Fact]
    public override Task should_fail_consume_when_callback_response_cannot_serialize()
    {
        return base.should_fail_consume_when_callback_response_cannot_serialize();
    }
}
