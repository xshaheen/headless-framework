// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Testcontainers.Kafka;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>Kafka container fixture pinned to <see cref="TestImages.Kafka"/>.</summary>
/// <remarks>
/// <para>
/// The fixture checks that the bootstrap port answers with the cluster id the broker stored inside the container. Kafka
/// writes the published port into its advertised listeners once, so a restart cannot move it to another port: when
/// another listener holds the port on the host, the start fails and names the port instead of letting clients reach
/// another broker.
/// </para>
/// <para>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private container.
/// Override <see cref="ShareContainer"/> to return <see langword="true"/> when every topic and consumer group created
/// by the suite is isolated under a unique prefix such as <see cref="KeyPrefix"/> (for example via
/// <c>Headless:Prefix</c>); when <see cref="SharedTestContainers.IsEnabled"/> is also <see langword="true"/>,
/// concurrent runs share one long-lived Kafka container per image under a process lease and leave it running on dispose.
/// </para>
/// </remarks>
public class HeadlessKafkaFixture : IAsyncLifetime
{
    private KafkaContainer? _container;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared Kafka container when
    /// <see cref="SharedTestContainers.IsEnabled"/> is <see langword="true"/>. Defaults to <see langword="false"/>.
    /// Override to return <see langword="true"/> only when the suite isolates every topic and consumer group under a
    /// per-run prefix such as <see cref="KeyPrefix"/>.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.Kafka"/> unless overridden. Override it to run another
    /// version or a variant of the same server.
    /// </summary>
    protected virtual string Image => TestImages.Kafka;

    /// <summary>
    /// Gets a unique per-fixture prefix (<c>t-</c> plus 10 lowercase hex digits) valid for <c>Headless:Prefix</c>, so
    /// fixtures sharing one Kafka container keep their topics and consumer groups isolated.
    /// </summary>
    public string KeyPrefix { get; } = SharedTestContainers.NewIsolationPrefix();

    /// <summary>Gets the started container, for its bootstrap address or mapped port.</summary>
    public KafkaContainer Container =>
        _container ?? throw new InvalidOperationException("The Kafka fixture has not been initialized.");

    /// <summary>Gets the Kafka bootstrap server address.</summary>
    public string ConnectionString => Container.GetBootstrapAddress();

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared broker keeps one configuration for every run.
    /// </summary>
    protected virtual KafkaBuilder Configure()
    {
        return new KafkaBuilder(Image);
    }

    /// <summary>
    /// Starts or attaches to the Kafka container and verifies that the bootstrap port reaches this container's broker.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A fixture that shares its container also overrides <see cref="Configure"/>.
    /// </exception>
    protected virtual async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        _shared = SharedTestContainers.IsEnabled && ShareContainer;

        if (ShareContainer)
        {
            SharedTestContainers.ThrowIfSharedOverridesMethod(
                this,
                typeof(HeadlessKafkaFixture),
                nameof(Configure),
                Type.EmptyTypes,
                "Kafka broker"
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("kafka", image, string.Empty) : null;
        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, sharedName),
                (container, ct) =>
                    new PublishedPortCheck(KafkaBuilder.KafkaPort, PublishedPortProbes.KafkaClusterId).VerifyAsync(
                        container,
                        allowRestart: false,
                        ct
                    ),
                cancellationToken
            )
            .ConfigureAwait(false);
    }

    ValueTask IAsyncLifetime.InitializeAsync()
    {
        return InitializeAsync();
    }

    /// <summary>Disposes the fixture through <see cref="DisposeAsyncCore"/>.</summary>
    public async ValueTask DisposeAsync()
    {
        await DisposeAsyncCore().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    /// <summary>Removes the container unless it is shared.</summary>
    /// <remarks>A shared container is left running for the next fixture; disposing it would stop it under every other run.</remarks>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        var container = Interlocked.Exchange(ref _container, value: null);

        if (container is not null && !_shared)
        {
            await container.DisposeAsync().ConfigureAwait(false);
        }
    }

    private KafkaContainer _Build(string image, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<KafkaBuilder, KafkaContainer>(new KafkaBuilder(image), sharedName)
            : Configure();

        return builder.Build();
    }
}
