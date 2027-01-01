// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using Headless.Messaging;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Guarantees;
using Tests.Helpers;
using Tests.Toxiproxy;

namespace Tests;

/// <summary>
/// What a caller sees when a durable publish throws because the message store dropped its connection, and what a
/// retry of that publish does. The storage reaches its database through a Toxiproxy route that can drop the reply to
/// the outbox insert after the database committed it.
/// </summary>
/// <remarks>
/// The outbox does not deduplicate on the message id: a retried publish writes a second row and the message is sent
/// twice. The consumer's inbox keys on the message id, so the second delivery is admitted as a duplicate and the
/// handler does not run again. Each delivery here is admitted and executed the way a consuming host does it, without
/// a running host, so the test decides the order of the two deliveries.
/// </remarks>
public abstract class RetriedPublishConformanceTests : TestBase
{
    private const string _MessageName = "tests.retried-publish";
    private const string _ConsumerIdentity = "tests.retried-publish.consumer";

    /// <summary>Gets the host the database container publishes on, which the test reads through past the route.</summary>
    protected abstract string DatabaseHost { get; }

    /// <summary>Gets the host port the database container publishes, which the route forwards to.</summary>
    protected abstract int DatabaseHostPort { get; }

    /// <summary>
    /// Registers the raw storage under test, connecting through <paramref name="host"/> and <paramref name="port"/>,
    /// in a schema of its own, with a connect timeout of a few seconds.
    /// </summary>
    protected abstract void ConfigureStorageThrough(MessagingSetupBuilder setup, string host, int port);

    [Fact]
    [Guarantee("MSG-PUB-11")]
    public async Task should_run_the_handler_once_when_a_publish_whose_reply_was_lost_is_retried_with_its_message_id()
    {
        // given: a durable enqueue whose insert commits, but whose reply the route drops
        await using var route = await ToxiproxyDatabaseRoute.StartAsync(DatabaseHostPort, AbortToken);
        var state = new ConsumeState();
        await using var provider = await _BuildProviderAsync(route.Proxy, state);
        var messageId = Guid.NewGuid().ToString("N");

        var lostReply = await _PublishWithLostReplyAsync(provider, route.Proxy, messageId);

        lostReply.Should().BeAssignableTo<DbException>("the store's own exception reaches the caller unwrapped");
        (await _ReadPublishedAsync(provider, messageId))
            .Should()
            .ContainSingle("the insert committed although the publish threw, or this test proves nothing");

        // when: the caller retries the publish it saw fail, with the same message id
        var retry = await _EnqueueAsync(provider, messageId);

        // then: the outbox holds two rows for one message id, so the message is sent twice
        var published = await _ReadPublishedAsync(provider, messageId);
        published.Should().HaveCount(2, "the outbox does not deduplicate a publish on its message id");
        published.Select(row => row.StorageId).Should().Contain(retry.StorageId!.Value);

        // and: the consumer runs the handler for the first delivery and admits the second as a duplicate
        var dispositions = new List<InboxAdmissionDisposition>();
        foreach (var row in published)
        {
            dispositions.Add(await _ConsumeAsync(provider, row));
        }

        dispositions.Should().Equal(InboxAdmissionDisposition.Winner, InboxAdmissionDisposition.SucceededDuplicate);
        state.Runs.Should().Be(1, "the inbox suppresses the second delivery of one message id");
    }

    [Fact]
    public async Task should_report_a_lost_reply_and_a_failed_write_with_the_same_exception_type()
    {
        // given
        await using var route = await ToxiproxyDatabaseRoute.StartAsync(DatabaseHostPort, AbortToken);
        await using var provider = await _BuildProviderAsync(route.Proxy, new ConsumeState());
        var committedId = Guid.NewGuid().ToString("N");
        var failedId = Guid.NewGuid().ToString("N");

        // when: one publish loses the reply to a committed insert, and another cannot reach the database at all
        var lostReply = await _PublishWithLostReplyAsync(provider, route.Proxy, committedId);
        Exception? failedWrite;
        await route.Proxy.DisableAsync(AbortToken);
        try
        {
            failedWrite = await _TryEnqueueAsync(provider, failedId);
        }
        finally
        {
            await route.Proxy.EnableAsync(CancellationToken.None);
        }

        // then: only the store knows the outcome; the exception the caller catches does not say it
        (await _ReadPublishedAsync(provider, committedId)).Should().ContainSingle();
        (await _ReadPublishedAsync(provider, failedId)).Should().BeEmpty();
        lostReply.Should().BeAssignableTo<DbException>();
        failedWrite.Should().BeAssignableTo<DbException>();
        failedWrite!.GetType().Should().Be(lostReply!.GetType());
    }

    private async Task<ServiceProvider> _BuildProviderAsync(ToxiproxyProxy proxy, ConsumeState state)
    {
        var provider = _BuildProvider(proxy.Host, proxy.Port, state);

        // Applied through the route, which also leaves an open connection in the pool, so the publish that follows
        // sends its insert at once instead of opening a connection the held replies would refuse.
        await provider.ApplyMessagingSchemaAsync(AbortToken);

        return provider;
    }

    private ServiceProvider _BuildProvider(string host, int port, ConsumeState state)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(state);
        services.AddHeadlessMessaging(setup =>
        {
            setup.UseInMemory();
            ConfigureStorageThrough(setup, host, port);
        });
        services.ConfigureMessaging(messaging =>
        {
            messaging.Message(RetriedPublishMessage.Topic, MessageLanes.Queue);
            messaging.AddModule<RetriedPublishModule>();
        });

        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>
    /// Publishes while the route holds every reply from the database, and closes the connection once the insert has
    /// committed, which is what the client sees fail. The request still reaches the database; a connection closed on
    /// a timer instead could land before a slow insert commits, and the server then rolls the insert back.
    /// </summary>
    private async Task<Exception?> _PublishWithLostReplyAsync(
        IServiceProvider provider,
        ToxiproxyProxy proxy,
        string messageId
    )
    {
        // A timeout of 0 drops the replies and leaves the connection open until the proxy is disabled.
        await proxy.AddToxicAsync(
            "lost-publish-reply",
            "timeout",
            new Dictionary<string, object>(StringComparer.Ordinal) { ["timeout"] = 0 },
            AbortToken
        );
        try
        {
            await using var direct = _BuildProvider(DatabaseHost, DatabaseHostPort, new ConsumeState());
            var publish = _TryEnqueueAsync(provider, messageId).AsTask();

            // The publish ends on its own only when it fails before the insert commits, such as on a connection it could
            // not open or the command timeout; the caller's precondition then reports the missing row. The default
            // command timeout stays, so that timer is far past any insert the cut has to wait for.
            await Eventually.UntilAsync(
                async token => publish.IsCompleted || (await _ReadPublishedAsync(direct, messageId, token)).Count > 0,
                cancellationToken: AbortToken
            );
            await proxy.DisableAsync(AbortToken);

            return await publish;
        }
        finally
        {
            await proxy.ResetServerAsync(CancellationToken.None);
        }
    }

    private async Task<PublishReceipt> _EnqueueAsync(IServiceProvider provider, string messageId)
    {
        await using var scope = provider.CreateAsyncScope();

        return await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(
                RetriedPublishMessage.Topic,
                new RetriedPublishMessage(messageId),
                new QueueOptions { MessageId = messageId, DeliveryMode = DeliveryMode.Durable },
                AbortToken
            );
    }

    private ValueTask<Exception?> _TryEnqueueAsync(IServiceProvider provider, string messageId) =>
        Record.ExceptionAsync(async () => _ = await _EnqueueAsync(provider, messageId));

    private static Task<IReadOnlyList<MessageView>> _ReadPublishedAsync(IServiceProvider provider, string messageId) =>
        _ReadPublishedAsync(provider, messageId, AbortToken);

    private static async Task<IReadOnlyList<MessageView>> _ReadPublishedAsync(
        IServiceProvider provider,
        string messageId,
        CancellationToken cancellationToken
    )
    {
        var page = await provider
            .GetRequiredService<IDataStorage>()
            .GetMonitoringApi()
            .GetMessagesAsync(
                new MessageQuery
                {
                    MessageType = MessageType.Publish,
                    Name = _MessageName,
                    Lane = MessageLane.Queue,
                    PageSize = 50,
                },
                cancellationToken
            );

        return [.. page.Items.Where(row => string.Equals(row.MessageId, messageId, StringComparison.Ordinal))];
    }

    /// <summary>
    /// Delivers one published row to the consumer as a consuming host does: admit it through the inbox, and run the
    /// handler only when the admission wins.
    /// </summary>
    private async Task<InboxAdmissionDisposition> _ConsumeAsync(IServiceProvider provider, MessageView row)
    {
        var storage = provider.GetRequiredService<IDataStorage>();
        var stored = await storage.GetMonitoringApi().GetPublishedMessageAsync(row.StorageId, AbortToken);
        stored.Should().NotBeNull();
        var delivered = provider.GetRequiredService<IMessageSerializer>().Deserialize(stored!.Content)!;
        var descriptor = provider
            .GetRequiredService<MethodMatcherCache>()
            .GetCandidatesBySubscriptionName()
            .Values.SelectMany(descriptors => descriptors)
            .Single();

        var admission = await storage.AdmitReceivedMessageAsync(
            descriptor.MessageName,
            descriptor.ConsumerIdentity!,
            delivered.Headers[Headers.ContractVersion]!,
            new MediumMessage
            {
                StorageId = Guid.Empty,
                Origin = delivered,
                Content = stored.Content,
                Lane = MessageLane.Queue,
            },
            cancellationToken: AbortToken
        );

        if (admission.ShouldDispatch)
        {
            admission.Message.Origin = delivered;
            await using var dispatchScope = provider.CreateAsyncScope();
            var result = await provider
                .GetRequiredService<ISubscribeExecutor>()
                .ExecuteAsync(admission.Message, dispatchScope.ServiceProvider, descriptor, AbortToken);
            result.Succeeded.Should().BeTrue("{0}", result.Exception);
        }

        return admission.Disposition;
    }

    public sealed record RetriedPublishMessage(string Id)
    {
        public static readonly SignalTopic<RetriedPublishMessage> Topic = new("tests.retried-publish");
    }

    public sealed class ConsumeState
    {
        private int _runs;

        public int Runs => Volatile.Read(ref _runs);

        public void RecordRun() => Interlocked.Increment(ref _runs);
    }

    public sealed class RetriedPublishModule : IMessagingModule
    {
        public static void Register(MessagingCatalogBuilder catalog)
        {
            catalog.AddTopic(RetriedPublishMessage.Topic);

            catalog.AddQueueConsumer<RetriedPublishConsumer, RetriedPublishMessage>(
                _ConsumerIdentity,
                TestConsumerDispatch.FromServices<RetriedPublishConsumer, RetriedPublishMessage>()
            );
        }
    }

    public sealed class RetriedPublishConsumer(ConsumeState state) : IConsume<RetriedPublishMessage>
    {
        public ValueTask<Result> ConsumeAsync(
            ConsumeContext<RetriedPublishMessage> context,
            CancellationToken cancellationToken
        )
        {
            state.RecordRun();
            return ValueTask.FromResult(Result.Success);
        }
    }
}
