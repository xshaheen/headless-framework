// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Builders;
using Testcontainers.LocalStack;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// LocalStack (AWS emulator) container fixture pinned to <see cref="TestImages.LocalStack"/>.
/// Subclass to enable specific AWS services (e.g., S3, SQS, SNS) via environment variables or opt into cross-process
/// container sharing.
/// </summary>
/// <remarks>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private container.
/// Override <see cref="ShareContainer"/> to return <see langword="true"/> when every bucket, queue, and topic created
/// by the suite is isolated under a unique prefix such as <see cref="KeyPrefix"/>; when
/// <see cref="SharedTestContainers.IsEnabled"/> is also <see langword="true"/>, concurrent runs share one long-lived
/// LocalStack container per image under a process lease and leave it running on dispose.
/// </remarks>
public class HeadlessLocalStackFixture : IAsyncLifetime
{
    private LocalStackContainer? _container;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared LocalStack container when
    /// <see cref="SharedTestContainers.IsEnabled"/> is <see langword="true"/>. Defaults to <see langword="false"/>.
    /// Override to return <see langword="true"/> only when the suite isolates every bucket, queue, and topic under a
    /// per-run prefix such as <see cref="KeyPrefix"/>.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.LocalStack"/> unless overridden. Override it to run
    /// another version or a variant of the same server.
    /// </summary>
    protected virtual string Image => TestImages.LocalStack;

    /// <summary>
    /// Gets a unique per-fixture prefix (<c>t-</c> plus 10 lowercase hex digits) valid for S3 bucket, SQS/SNS, and
    /// <c>Headless:Prefix</c> naming, so fixtures sharing one LocalStack container stay isolated.
    /// </summary>
    public string KeyPrefix { get; } = SharedTestContainers.NewIsolationPrefix();

    /// <summary>
    /// Gets the check that proves the container's edge port reaches this container's LocalStack, by its session id.
    /// Start a private container that a test stopped through its <see cref="PublishedPortCheck.StartAsync"/>, so a
    /// restart that lands on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; } =
        new(LocalStackBuilder.LocalStackPort, PublishedPortProbes.LocalStackSessionId);

    /// <summary>Gets the started container, for its connection string or mapped ports.</summary>
    public LocalStackContainer Container =>
        _container ?? throw new InvalidOperationException("The LocalStack fixture has not been initialized.");

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared server keeps one configuration for every run.
    /// </summary>
    protected virtual LocalStackBuilder Configure()
    {
        return _CreateBaseBuilder(Image);
    }

    /// <summary>
    /// Starts or attaches to the LocalStack container and verifies that its published port reaches this container.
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
                typeof(HeadlessLocalStackFixture),
                nameof(Configure),
                Type.EmptyTypes,
                "LocalStack server"
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("localstack", image, string.Empty) : null;
        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, sharedName),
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

    private LocalStackContainer _Build(string image, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<LocalStackBuilder, LocalStackContainer>(
                _CreateBaseBuilder(image),
                sharedName
            )
            : Configure();

        return builder.Build();
    }

    private static LocalStackBuilder _CreateBaseBuilder(string image)
    {
        // Replaces the module's wait, an HTTP health request through the published port: behind another host listener
        // on that port it never succeeds, and the start would stall before the port check could move the container.
        return new LocalStackBuilder(image).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready."));
    }
}
