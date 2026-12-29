// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Builders;
using Testcontainers.Nats;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// NATS container fixture pinned to <see cref="TestImages.Nats"/>.
/// Subclass to enable JetStream (<see cref="EnableJetStream"/>), opt into cross-process container sharing
/// (<see cref="ShareContainer"/>), or add stream definitions.
/// </summary>
/// <remarks>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private container.
/// Override <see cref="ShareContainer"/> to return <see langword="true"/> when every stream and subject written by the
/// suite is isolated under a unique prefix such as <see cref="KeyPrefix"/> (for example via <c>Headless:Prefix</c>);
/// when <see cref="SharedTestContainers.IsEnabled"/> is also <see langword="true"/>, concurrent runs share one
/// long-lived NATS container per image and JetStream mode under a process lease and leave it running on dispose.
/// </remarks>
public class HeadlessNatsFixture : IAsyncLifetime
{
    private NatsContainer? _container;
    private bool _shared;

    /// <summary>Creates the fixture.</summary>
    public HeadlessNatsFixture()
    {
        PortCheck = new(NatsBuilder.NatsClientPort, PublishedPortProbes.NatsServerName(ServerName));
    }

    /// <summary>
    /// Gets whether this fixture may attach to the shared NATS container when <see cref="SharedTestContainers.IsEnabled"/>
    /// is <see langword="true"/>. Defaults to <see langword="false"/>. Override to return <see langword="true"/> only
    /// when the suite isolates every stream and subject under a per-run prefix such as <see cref="KeyPrefix"/>.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets whether the NATS server starts with JetStream enabled (<c>-js</c>). Defaults to <see langword="false"/>.
    /// When <see cref="ShareContainer"/> is <see langword="true"/>, JetStream-enabled and plain servers share separate
    /// containers.
    /// </summary>
    protected virtual bool EnableJetStream => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.Nats"/> unless overridden. Override it to run another
    /// version or a variant of the same server.
    /// </summary>
    protected virtual string Image => TestImages.Nats;

    /// <summary>
    /// Gets a unique per-fixture prefix (<c>t-</c> plus 10 lowercase hex digits) valid for <c>Headless:Prefix</c>, so
    /// fixtures sharing one NATS container keep their streams and subjects isolated.
    /// </summary>
    public string KeyPrefix { get; } = SharedTestContainers.NewIsolationPrefix();

    /// <summary>
    /// Gets the name the server starts with (<c>--server_name</c>), which it greets every client with, so the port check
    /// tells it apart from another NATS server. An override of <see cref="Configure"/> that builds its own
    /// <see cref="NatsBuilder"/> must pass it too.
    /// </summary>
    protected string ServerName { get; private set; } = $"headless-{Guid.NewGuid():N}";

    /// <summary>
    /// Gets the check that proves the container's client port reaches this container's server, by the name it greets
    /// with. Start a private container that a test stopped through its <see cref="PublishedPortCheck.StartAsync"/>, so a
    /// restart that lands on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; private set; }

    /// <summary>Gets the started container, for its connection string, mapped port, or management endpoint.</summary>
    public NatsContainer Container =>
        _container ?? throw new InvalidOperationException("The NATS fixture has not been initialized.");

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared server keeps one configuration for every run.
    /// </summary>
    protected virtual NatsBuilder Configure()
    {
        return _CreateBaseBuilder(Image, ServerName, EnableJetStream);
    }

    /// <summary>
    /// Starts or attaches to the NATS container and verifies that the published port reaches this container's server.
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
                typeof(HeadlessNatsFixture),
                nameof(Configure),
                Type.EmptyTypes,
                "NATS server"
            );
        }

        var image = Image;
        var jetStream = EnableJetStream;
        var sharedName = _shared
            ? SharedTestContainers.ContainerName("nats", image, jetStream ? "js" : string.Empty)
            : null;

        if (sharedName is not null)
        {
            ServerName = sharedName;
            PortCheck = new(NatsBuilder.NatsClientPort, PublishedPortProbes.NatsServerName(sharedName));
        }

        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, jetStream, sharedName),
                (container, ct) => PortCheck.VerifyAsync(container, allowRestart: !_shared, ct),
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

    private NatsContainer _Build(string image, bool jetStream, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<NatsBuilder, NatsContainer>(
                _CreateBaseBuilder(image, sharedName, jetStream),
                sharedName
            )
            : Configure();

        return builder.Build();
    }

    private static NatsBuilder _CreateBaseBuilder(string image, string serverName, bool jetStream)
    {
        string[] args = jetStream ? ["-js", "--server_name", serverName] : ["--server_name", serverName];

        return new NatsBuilder(image)
            .WithCommand(args)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server is ready"));
    }
}
