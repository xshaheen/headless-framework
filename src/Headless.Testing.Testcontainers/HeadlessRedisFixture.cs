// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Testcontainers.Redis;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// Redis container fixture pinned to <see cref="TestImages.Redis"/>.
/// Subclass to add per-project setup (e.g., connection multiplexers, script loaders) or to opt into cross-process
/// container sharing.
/// </summary>
/// <remarks>
/// <para>
/// The fixture starts once the server answers through the published port with its own <c>run_id</c>, and starts a
/// private container again on another port while another listener holds that port on the host.
/// </para>
/// <para>
/// By default, <see cref="ShareContainer"/> is <see langword="false"/> so each fixture gets a private container where
/// <see cref="FlushAllAsync"/> is safe. Override <see cref="ShareContainer"/> to return <see langword="true"/> when
/// every key, lock, and channel written by the suite is isolated under a unique prefix such as
/// <see cref="KeyPrefix"/> (for example via <c>Headless:Prefix</c>); when <see cref="SharedTestContainers.IsEnabled"/>
/// is also <see langword="true"/>, concurrent runs share one long-lived Redis container per image under a process
/// lease and leave it running on dispose.
/// </para>
/// </remarks>
[PublicAPI]
public class HeadlessRedisFixture : IAsyncLifetime
{
    private RedisContainer? _container;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared Redis container when <see cref="SharedTestContainers.IsEnabled"/>
    /// is <see langword="true"/>. Defaults to <see langword="false"/> because existing suites call
    /// <see cref="FlushAllAsync"/>. Override to return <see langword="true"/> only when the suite isolates every key
    /// under a per-run prefix such as <see cref="KeyPrefix"/> and never flushes the server.
    /// </summary>
    protected virtual bool ShareContainer => false;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.Redis"/> unless overridden. Override it to run another
    /// version or a variant of the same server. When <see cref="ShareContainer"/> is <see langword="true"/>, the image
    /// is part of the shared container's name, so fixtures on different images share separate servers.
    /// </summary>
    protected virtual string Image => TestImages.Redis;

    /// <summary>
    /// Gets a unique per-fixture key prefix (<c>t-</c> plus 10 lowercase hex digits) valid for <c>Headless:Prefix</c>,
    /// so fixtures sharing one Redis container keep their keys, locks, and channels isolated without flushing.
    /// </summary>
    public string KeyPrefix { get; } = $"t-{Guid.NewGuid().ToString("N")[..10]}";

    /// <summary>
    /// Gets the check that proves the container's published port reaches this container's server. Start a private
    /// container that a test stopped through its <see cref="PublishedPortCheck.StartAsync"/>, so a restart that lands
    /// on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; } = new(RedisBuilder.RedisPort, PublishedPortProbes.RedisRunId);

    /// <summary>Gets the started container, for its connection string, mapped port, or command execution.</summary>
    public RedisContainer Container =>
        _container ?? throw new InvalidOperationException("The Redis fixture has not been initialized.");

    /// <summary>
    /// Adjusts a private container's builder. Override only when <see cref="ShareContainer"/> is
    /// <see langword="false"/>: a shared server keeps one configuration for every run.
    /// </summary>
    protected virtual RedisBuilder Configure()
    {
        // The module's own in-container ping is the wait; the port check after the start proves the host can reach it.
        return new RedisBuilder(Image);
    }

    /// <summary>
    /// Starts or attaches to the Redis container and verifies that the published port reaches this container's server.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A fixture that shares its container also overrides <see cref="Configure"/>.
    /// </exception>
    protected virtual async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        _shared = SharedTestContainers.IsEnabled && ShareContainer;

        if (ShareContainer && _OverridesConfigure())
        {
            throw new InvalidOperationException(
                $"{GetType().Name} overrides Configure, so it must also return false from ShareContainer: a shared Redis server keeps one configuration for every run."
            );
        }

        var image = Image;
        var sharedName = _shared ? SharedTestContainers.ContainerName("redis", image, string.Empty) : null;
        _container = await SharedTestContainers
            .StartAsync(sharedName, () => _Build(image, sharedName), cancellationToken)
            .ConfigureAwait(false);
        await PortCheck.VerifyAsync(_container, allowRestart: !_shared, cancellationToken).ConfigureAwait(false);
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
        if (_container is not null && !_shared)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Deletes every key in every database of a private container.</summary>
    /// <remarks>
    /// Refused when the fixture is running on a shared container, because <c>FLUSHALL</c> would wipe keys written by
    /// concurrent test runs. Isolate keys with <see cref="KeyPrefix"/> or leave <see cref="ShareContainer"/> as
    /// <see langword="false"/>.
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// The fixture is running on a shared container, has not been initialized, or <c>redis-cli</c> failed.
    /// </exception>
    public Task FlushAllAsync(CancellationToken cancellationToken = default)
    {
        if (_shared)
        {
            throw new InvalidOperationException(
                "FlushAllAsync cannot be called on a shared Redis container because it would delete keys belonging to "
                    + "other test runs. Isolate keys with KeyPrefix or return false from ShareContainer."
            );
        }

        return Container.FlushAllAsync(cancellationToken);
    }

    private RedisContainer _Build(string image, string? sharedName)
    {
        var builder = sharedName is not null
            ? SharedTestContainers.AsShared<RedisBuilder, RedisContainer>(new RedisBuilder(image), sharedName)
            : Configure();

        return builder.Build();
    }

    private bool _OverridesConfigure()
    {
        for (var type = GetType(); type is not null && type != typeof(HeadlessRedisFixture); type = type.BaseType)
        {
            if (
                type.GetMethod(
                    nameof(Configure),
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
                    Type.EmptyTypes
                )
                is not null
            )
            {
                return true;
            }
        }

        return false;
    }
}
