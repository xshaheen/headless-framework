// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless;
using Headless.Blobs;
using Headless.Messaging;
using Headless.Messaging.ClaimCheck;
using Headless.Messaging.ClaimCheck.Internal;
using Headless.Messaging.Transport;
using Headless.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Tests;

/// <summary>Builds the package's internals over an in-memory store, a fake clock, and stubbed messaging registries.</summary>
internal sealed class ClaimCheckTestKit
{
    public const string Container = "claims";

    public TimerSignalingFakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));

    public InMemoryBlobStorage Storage { get; } = new();

    public ClaimCheckOptions Options { get; } = new() { Container = Container, Retention = TimeSpan.FromDays(40) };

    public MessagingOptions Messaging { get; } =
        new() { FailedMessageExpiredAfter = (int)TimeSpan.FromDays(15).TotalSeconds };

    public ServiceCollection Services { get; } = new();

    public ClaimCheckTestKit()
    {
        Storage.Now = Clock.GetUtcNow;
    }

    // No claimed routes, so the window is the failed-message expiry; the simulator tests cover routes and consumers.
    public ClaimCheckReplayWindow ReplayWindow()
    {
        var metadata = Substitute.For<IMessageMetadataRegistry>();
        metadata.GetAll().Returns([]);
        var consumers = Substitute.For<IConsumerRegistry>();
        consumers.GetAll().Returns([]);

        return new ClaimCheckReplayWindow(Microsoft.Extensions.Options.Options.Create(Messaging), metadata, consumers);
    }

    public IServiceProvider Provider(bool registerStorage = true)
    {
        if (registerStorage)
        {
            Services.AddSingleton<IBlobStorage>(Storage);
        }

        return Services.BuildServiceProvider();
    }

    public BlobMessageClaimCheck ClaimCheck(IServiceProvider? provider = null) =>
        new(
            provider ?? Provider(),
            Microsoft.Extensions.Options.Options.Create(Options),
            ReplayWindow(),
            Clock,
            new SequentialGuidGenerator(SequentialGuidType.Version7)
        );

    public static MessageClaimStoreContext StoreContext(
        string messageName = "orders.created",
        DateTimeOffset? notBefore = null
    ) =>
        new()
        {
            MessageName = messageName,
            Lane = MessageLane.Queue,
            MessageId = "m-1",
            NotBefore = notBefore,
        };
}
