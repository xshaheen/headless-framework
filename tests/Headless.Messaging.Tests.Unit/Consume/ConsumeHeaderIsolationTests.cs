// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Messaging;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Tests.Helpers;
using Tests.Simulation;

namespace Tests.Consume;

/// <summary>
/// What one attempt does to the headers it sees stays in that attempt: the next attempt and the stored row carry the
/// headers the message arrived with, and the failure messaging records on the row never reaches a context an earlier
/// attempt still holds.
/// </summary>
public sealed class ConsumeHeaderIsolationTests : TestBase
{
    private const string _CustomHeader = "x-tests-region";
    private const string _InjectedHeader = "x-tests-injected";
    private const string _ReplyHeader = "x-tests-reply";

    private readonly HeaderIsolationProbe _probe = new();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_keep_an_attempts_header_changes_out_of_the_next_attempt_and_the_stored_row(bool batch)
    {
        // given: the first attempt tries to change what it was given, sets a reply header, and fails. It asserts nothing
        // itself, because messaging would retry a failed assertion like any other handler failure.
        var refusedWrites = 0;
        _probe.OnFirstAttempt = context =>
        {
            var headers = (IDictionary<string, string?>)context.Headers;
            Action[] writes = [() => headers[_InjectedHeader] = "leaked", () => headers.Remove(_CustomHeader)];

            foreach (var write in writes)
            {
                try
                {
                    write();
                }
                catch (NotSupportedException)
                {
                    refusedWrites++;
                }
            }

            context.SetResponseHeader(_ReplyHeader, "leaked");
        };
        await using var host = await _StartAsync(batch);

        // when
        await _EnqueueAsync(host);
        await host.WithinBoundAsync(_probe.SecondAttempt, AbortToken);

        // then: the retry sees the arrival headers plus the failure messaging recorded, and nothing the attempt did
        refusedWrites.Should().Be(2);
        _probe.Attempts.Should().HaveCount(2);
        var (first, second) = (_probe.Attempts[0], _probe.Attempts[1]);
        second.Context.Should().NotBeSameAs(first.Context);
        second.HeadersAtStart.Should().NotContainKeys(_InjectedHeader, _ReplyHeader).And.ContainKey(Headers.Exception);
        second
            .HeadersAtStart.Where(static header =>
                !string.Equals(header.Key, Headers.Exception, StringComparison.Ordinal)
            )
            .Should()
            .BeEquivalentTo(first.HeadersAtStart);
        second.HadResponseHeaders.Should().BeFalse();

        // then: the context the failed attempt still holds reads as it did when that attempt ran
        first.Context.Headers.Should().BeEquivalentTo(first.HeadersAtStart);
        first.Context.Headers.Should().NotContainKey(Headers.Exception);

        // then: the row stores the failure and none of the attempt's changes
        var stored = await _StoredRowAsync(host);
        stored.Origin.Headers.Should().NotContainKeys(_InjectedHeader, _ReplyHeader);
        stored.Origin.Headers.Should().Contain(_CustomHeader, "eu").And.ContainKey(Headers.Exception);
    }

    private Task<SimulationHost> _StartAsync(bool batch) =>
        SimulationHost.StartAsync(
            setup =>
            {
                if (batch)
                {
                    setup.AddModule<HeaderIsolationBatchModule>();
                    setup.Tune(HeaderIsolationBatchConsumer.Identity, static consumer =>
                        consumer
                            .Batch(1, TimeSpan.FromSeconds(2))
                            .FailurePolicy(static policy =>
                                policy.Immediate(1).Delayed(1, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5))
                            )
                    );
                }
                else
                {
                    setup.AddConsumer<HeaderIsolationConsumer>();
                    setup.Tune(HeaderIsolationConsumer.Identity, static consumer =>
                        consumer.FailurePolicy(static policy => policy.Immediate(1))
                    );
                }
            },
            services =>
            {
                services.AddSingleton(_probe);
                services.ConfigureMessaging(static messaging =>
                    messaging.Message(HeaderIsolationOrder.Topic, MessageLanes.Queue)
                );
            },
            broker: null,
            AbortToken
        );

    private static async Task _EnqueueAsync(SimulationHost host)
    {
        await using var scope = host.Services.CreateAsyncScope();
        await scope
            .ServiceProvider.GetRequiredService<IQueue>()
            .EnqueueAsync(
                HeaderIsolationOrder.Topic,
                new HeaderIsolationOrder("o-1"),
                new QueueOptions
                {
                    Headers = new Dictionary<string, string?>(StringComparer.Ordinal) { [_CustomHeader] = "eu" },
                },
                AbortToken
            );
    }

    private static async Task<MediumMessage> _StoredRowAsync(SimulationHost host)
    {
        var monitoring = host.Storage.GetMonitoringApi();
        var page = await monitoring.GetMessagesAsync(
            new MessageQuery
            {
                MessageType = MessageType.Subscribe,
                Name = HeaderIsolationOrder.Name,
                CurrentPage = 0,
                PageSize = 10,
            },
            AbortToken
        );
        var row = await monitoring.GetReceivedMessageAsync(
            page.Items.Should().ContainSingle().Which.StorageId,
            AbortToken
        );

        return row!;
    }
}

public sealed record HeaderIsolationOrder(string Id)
{
    public const string Name = "tests.headers.order";

    public static readonly SignalTopic<HeaderIsolationOrder> Topic = new(Name);
}

/// <summary>One attempt as the handler saw it: the context it was given and a copy of its headers at that moment.</summary>
public sealed record HeaderIsolationAttempt(
    ConsumeContext Context,
    IReadOnlyDictionary<string, string?> HeadersAtStart,
    bool HadResponseHeaders
);

/// <summary>Records each attempt, fails the first one, and completes <see cref="SecondAttempt"/> on the second.</summary>
public sealed class HeaderIsolationProbe
{
    private readonly ConcurrentQueue<HeaderIsolationAttempt> _attempts = new();
    private readonly TaskCompletionSource _second = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Action<ConsumeContext>? OnFirstAttempt { get; set; }

    public IReadOnlyList<HeaderIsolationAttempt> Attempts => [.. _attempts];

    /// <summary>Completes when the second attempt reaches the handler.</summary>
    public Task SecondAttempt => _second.Task;

    internal void Handle(ConsumeContext context)
    {
        _attempts.Enqueue(
            new HeaderIsolationAttempt(
                context,
                new Dictionary<string, string?>(context.Headers, StringComparer.Ordinal),
                context.ResponseHeaders is not null
            )
        );

        if (_attempts.Count == 1)
        {
            OnFirstAttempt?.Invoke(context);
            throw new TimeoutException("dependency timed out");
        }

        _second.TrySetResult();
    }
}

[QueueConsumer(Identity)]
public sealed class HeaderIsolationConsumer(HeaderIsolationProbe probe) : IConsume<HeaderIsolationOrder>
{
    public const string Identity = "tests.headers.single";

    public ValueTask<Result> ConsumeAsync(
        ConsumeContext<HeaderIsolationOrder> context,
        CancellationToken cancellationToken
    )
    {
        probe.Handle(context);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class HeaderIsolationBatchConsumer(HeaderIsolationProbe probe) : IConsumeBatch<HeaderIsolationOrder>
{
    public const string Identity = "tests.headers.batch";

    public ValueTask<Result> ConsumeAsync(
        ConsumeBatchContext<HeaderIsolationOrder> context,
        CancellationToken cancellationToken
    )
    {
        probe.Handle(context.Messages[0]);
        return ValueTask.FromResult(Result.Success);
    }
}

public sealed class HeaderIsolationBatchModule : IMessagingModule
{
    public static void Register(MessagingCatalogBuilder catalog)
    {
        catalog.AddTopic(HeaderIsolationOrder.Topic);

        catalog.AddQueueBatchConsumer<HeaderIsolationBatchConsumer, HeaderIsolationOrder>(
            HeaderIsolationBatchConsumer.Identity,
            static (services, context, cancellationToken) =>
                ActivatorUtilities
                    .CreateInstance<HeaderIsolationBatchConsumer>(services)
                    .ConsumeAsync((ConsumeBatchContext<HeaderIsolationOrder>)context, cancellationToken)
        );
    }
}
