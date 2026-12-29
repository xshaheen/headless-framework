// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// RustFS (S3-compatible object storage) container fixture pinned to <see cref="TestImages.RustFs"/>.
/// Use <see cref="ConnectionString"/>, <see cref="AccessKey"/>, and <see cref="SecretKey"/> to build a client.
/// Subclass to opt into cross-process container sharing (<see cref="ShareContainer"/>).
/// </summary>
/// <remarks>
/// <para>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private, empty server.
/// Override <see cref="ShareContainer"/> to return <see langword="true"/> when the suite creates only buckets of its own
/// and never lists, empties, or deletes a bucket it did not create: RustFS has no per-database isolation, so a shared
/// server isolates by bucket. Name every bucket under <see cref="KeyPrefix"/> (or another per-run value, such as a run
/// id) so concurrent runs never meet in one bucket, and delete only those buckets on teardown. When
/// <see cref="SharedTestContainers.IsEnabled"/> is also <see langword="true"/>, concurrent runs share one long-lived
/// RustFS container per image under a process lease and leave it running on dispose.
/// </para>
/// <para>
/// The shared server's bucket list is server-wide, so a test that asserts on the list of all buckets (for example a
/// <c>ListBuckets</c> count) sees other runs' buckets. Keep such a test on a private fixture or filter by prefix.
/// </para>
/// </remarks>
public class HeadlessRustFsFixture : IAsyncLifetime
{
    /// <summary>The container port RustFS serves the S3 API on.</summary>
    public const ushort RustFsPort = 9000;

    /// <summary>The access key the server starts with: RustFS's own default.</summary>
    public const string AccessKey = "rustfsadmin";

    /// <summary>The secret key the server starts with: RustFS's own default.</summary>
    public const string SecretKey = "rustfsadmin";

    private IContainer? _container;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared RustFS container when
    /// <see cref="SharedTestContainers.IsEnabled"/> is <see langword="true"/>. Defaults to <see langword="false"/>
    /// because a suite may expect a server with no bucket it did not create. Override to return <see langword="true"/>
    /// only when the suite names every bucket under <see cref="KeyPrefix"/> or another per-run value, and deletes only
    /// the buckets it created.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.RustFs"/> unless overridden. Override it to run another
    /// version or a variant of the same server. When <see cref="ShareContainer"/> is <see langword="true"/>, the image
    /// is part of the shared container's name, so fixtures on different images share separate servers.
    /// </summary>
    /// <remarks>The image's entrypoint must start <c>rustfs</c> serving <c>/data</c> with <c>curl</c> available for readiness.</remarks>
    protected virtual string Image => TestImages.RustFs;

    /// <summary>
    /// Gets a unique per-fixture prefix (<c>t-</c> plus 10 lowercase hex digits) that is valid in an S3 bucket name, so
    /// fixtures sharing one RustFS container keep their buckets apart: name a bucket <c>{KeyPrefix}-blobs</c>.
    /// </summary>
    public string KeyPrefix { get; } = SharedTestContainers.NewIsolationPrefix();

    /// <summary>Gets the started container, for its host name, mapped port, or command execution.</summary>
    public IContainer Container =>
        _container ?? throw new InvalidOperationException("The RustFS fixture has not been initialized.");

    /// <summary>Gets the S3 endpoint, an <c>http://</c> URL on the host port mapped to <see cref="RustFsPort"/>.</summary>
    public string ConnectionString =>
        new UriBuilder(Uri.UriSchemeHttp, Container.Hostname, Container.GetMappedPublicPort(RustFsPort)).ToString();

    /// <summary>
    /// Gets the check that proves the container's S3 port reaches this container: RustFS answers with no value of its
    /// own, so it sees the probe's open connection inside the container. Start a private container that a test stopped
    /// through its <see cref="PublishedPortCheck.StartAsync"/>, so a restart that lands on another host listener's port
    /// moves on.
    /// </summary>
    /// <remarks>
    /// On a shared container another run's open connection also shows inside the container, so the check still catches a
    /// port nothing answers on but cannot tell this container from another RustFS that holds the same host port.
    /// </remarks>
    public PublishedPortCheck PortCheck { get; } =
        new(
            RustFsPort,
            PublishedPortProbes.ConnectionSeenInside(
                "GET /health/ready HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray()
            )
        );

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared server keeps one configuration for every run.
    /// </summary>
    protected virtual ContainerBuilder Configure()
    {
        return _CreateBaseBuilder(Image);
    }

    /// <summary>
    /// Starts or attaches to the RustFS container and verifies that the published port reaches this container.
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
                typeof(HeadlessRustFsFixture),
                nameof(Configure),
                Type.EmptyTypes,
                "RustFS server"
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("rustfs", image, string.Empty) : null;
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

    private IContainer _Build(string image, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<ContainerBuilder, IContainer>(_CreateBaseBuilder(image), sharedName)
            : Configure();

        return builder.Build();
    }

    private static ContainerBuilder _CreateBaseBuilder(string image)
    {
        return new ContainerBuilder(image)
            .WithPortBinding(RustFsPort, assignRandomHostPort: true)
            .WithEnvironment("RUSTFS_ACCESS_KEY", AccessKey)
            .WithEnvironment("RUSTFS_SECRET_KEY", SecretKey)
            // Checked inside the container once both /health/ready and an authenticated SigV4 S3 ListBuckets call
            // succeed: RustFS serves /health/ready before its S3 IAM/storage layer finishes initializing, which
            // otherwise fails the first bucket call with HTTP 503 ("Server not initialized yet, please try again").
            // A readiness request through the host would wait forever on a port another listener holds; the port check
            // after the start covers the host path.
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    .UntilCommandIsCompleted(
                        "sh",
                        "-c",
                        $"curl -fsS http://127.0.0.1:{RustFsPort}/health/ready >/dev/null && curl -fsS --aws-sigv4 \"aws:amz:us-east-1:s3\" --user \"$RUSTFS_ACCESS_KEY:$RUSTFS_SECRET_KEY\" http://127.0.0.1:{RustFsPort}/ >/dev/null"
                    )
            );
    }
}
