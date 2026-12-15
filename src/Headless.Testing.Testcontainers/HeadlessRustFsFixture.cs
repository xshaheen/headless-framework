// Copyright (c) Mahmoud Shaheen. All rights reserved.

using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Testcontainers.Xunit;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// Shared RustFS (S3-compatible object storage) container fixture pinned to <see cref="TestImages.RustFs"/>.
/// Use <see cref="ConnectionString"/>, <see cref="AccessKey"/>, and <see cref="SecretKey"/> to build a client.
/// </summary>
[PublicAPI]
public class HeadlessRustFsFixture() : ContainerFixture<ContainerBuilder, IContainer>(TestContextMessageSink.Instance)
{
    /// <summary>The container port RustFS serves the S3 API on.</summary>
    public const ushort RustFsPort = 9000;

    /// <summary>The access key the server starts with: RustFS's own default.</summary>
    public const string AccessKey = "rustfsadmin";

    /// <summary>The secret key the server starts with: RustFS's own default.</summary>
    public const string SecretKey = "rustfsadmin";

    /// <summary>Gets the S3 endpoint, an <c>http://</c> URL on the host port mapped to <see cref="RustFsPort"/>.</summary>
    public string ConnectionString =>
        new UriBuilder(Uri.UriSchemeHttp, Container.Hostname, Container.GetMappedPublicPort(RustFsPort)).ToString();

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.RustFs"/> unless overridden. Override it to run another
    /// version or a variant of the same server.
    /// </summary>
    /// <remarks>The image's entrypoint must start <c>rustfs</c> serving <c>/data</c> with <c>curl</c> available for readiness.</remarks>
    protected virtual string Image => TestImages.RustFs;

    /// <summary>
    /// Gets the check that proves the container's S3 port reaches this container: RustFS answers with no value of its
    /// own, so it sees the probe's open connection inside the container. Start a container that a test stopped through
    /// its <see cref="PublishedPortCheck.StartAsync"/>, so a restart that lands on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; } =
        new(
            RustFsPort,
            PublishedPortProbes.ConnectionSeenInside(
                "GET /health/ready HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray()
            )
        );

    protected override ContainerBuilder Configure()
    {
        return new ContainerBuilder(Image)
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

    /// <inheritdoc />
    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync().ConfigureAwait(false);
        await PortCheck
            .VerifyAsync(Container, cancellationToken: TestContext.Current.CancellationToken)
            .ConfigureAwait(false);
    }
}
