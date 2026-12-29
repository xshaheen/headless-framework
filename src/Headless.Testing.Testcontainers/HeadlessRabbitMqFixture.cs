// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using DotNet.Testcontainers.Containers;
using Testcontainers.RabbitMq;
using Xunit;

namespace Headless.Testing.Testcontainers;

/// <summary>
/// RabbitMQ test fixture pinned to <see cref="TestImages.RabbitMq"/> that gives each fixture a virtual host of its own.
/// </summary>
/// <remarks>
/// <para>
/// Connect through <see cref="ConnectionString"/>, or through <see cref="HostName"/>, <see cref="Port"/>,
/// <see cref="UserName"/>, <see cref="Password"/>, and <see cref="VirtualHost"/>. The fixture creates the virtual host
/// on start. On dispose it deletes the virtual host, with every exchange and queue in it, from a shared container, and
/// removes a private container with its virtual host. Pass <c>-p</c> <see cref="VirtualHost"/>
/// to any <c>rabbitmqctl</c> command run through <see cref="Container"/>.
/// </para>
/// <para>
/// When <see cref="SharedTestContainers.IsEnabled"/> and <see cref="ShareContainer"/> are both true, every fixture
/// attaches to one long-lived RabbitMQ container instead of starting its own. A fixture that starts later deletes the
/// virtual hosts no connection is using, so a killed run leaves nothing behind for the next one.
/// </para>
/// <para>
/// Override <see cref="ConfigureContainer"/> only together with <see cref="ShareContainer"/> returning
/// <see langword="false"/>, as a fixture that stops or restarts its broker must.
/// </para>
/// </remarks>
public class HeadlessRabbitMqFixture : IAsyncLifetime
{
    private static readonly TimeSpan _PollTimeout = TimeSpan.FromSeconds(30);

    private RabbitMqContainer? _container;
    private RabbitMqVirtualHostOwnership? _ownership;
    private bool _shared;

    /// <summary>
    /// Gets whether this fixture may attach to the shared RabbitMQ container when sharing is on. Override it to return
    /// <see langword="false"/> for a fixture that stops, pauses, or restarts its broker, or whose tests read
    /// broker-wide state another run would disturb.
    /// </summary>
    protected virtual bool ShareContainer => true;

    /// <summary>
    /// Gets the image the fixture runs, <see cref="TestImages.RabbitMq"/> unless overridden. Override it to run another
    /// version or a variant of the same server. The image is part of the shared container's name, so fixtures on
    /// different images share separate brokers and never attach to each other's.
    /// </summary>
    /// <remarks>The image must keep the official <c>rabbitmq</c> entrypoint and <c>rabbitmqctl</c>, which the fixture uses.</remarks>
    protected virtual string Image => TestImages.RabbitMq;

    /// <summary>
    /// Gets the check that proves the container's AMQP port reaches this container's broker, by the host name in its
    /// cluster name. Start a private container that a test stopped through its <see cref="PublishedPortCheck.StartAsync"/>,
    /// so a restart that lands on another host listener's port moves on.
    /// </summary>
    public PublishedPortCheck PortCheck { get; } =
        new(RabbitMqBuilder.RabbitMqPort, PublishedPortProbes.RabbitMqClusterName);

    /// <summary>Gets the started container, for its host, mapped port, or command execution.</summary>
    public RabbitMqContainer Container =>
        _container ?? throw new InvalidOperationException("The RabbitMQ fixture has not been initialized.");

    /// <summary>Gets the virtual host this fixture owns.</summary>
    public string VirtualHost => Ownership.VirtualHost;

    /// <summary>Gets the AMQP URI of this fixture's virtual host.</summary>
    public string ConnectionString
    {
        get
        {
#pragma warning disable RS0030 // The one sanctioned call: it supplies host, port, and credentials, and the virtual host is replaced.
            var uri = new UriBuilder(Container.GetConnectionString())
            {
                Path = "/" + Uri.EscapeDataString(VirtualHost),
            };
#pragma warning restore RS0030
            return uri.Uri.ToString();
        }
    }

    /// <summary>Gets the broker's host name.</summary>
    public string HostName => Container.Hostname;

    /// <summary>Gets the broker's host-mapped AMQP port.</summary>
    public int Port => Container.GetMappedPublicPort(RabbitMqBuilder.RabbitMqPort);

#pragma warning disable CA1822 // Instance members on purpose: tests read every connection setting from the fixture they were given.
    /// <summary>Gets the broker user name.</summary>
    public string UserName => RabbitMqBuilder.DefaultUsername;

    /// <summary>Gets the broker password.</summary>
    public string Password => RabbitMqBuilder.DefaultPassword;
#pragma warning restore CA1822

    private RabbitMqVirtualHostOwnership Ownership =>
        _ownership ?? throw new InvalidOperationException("The RabbitMQ fixture has not been initialized.");

    /// <summary>Adjusts a private container's builder, for a fixture whose <see cref="ShareContainer"/> is false.</summary>
    protected virtual RabbitMqBuilder ConfigureContainer(RabbitMqBuilder builder)
    {
        return builder;
    }

    /// <summary>Starts or attaches to the RabbitMQ container, then creates the fixture's virtual host.</summary>
    /// <exception cref="InvalidOperationException">
    /// A fixture that shares its container also overrides <see cref="ConfigureContainer"/>.
    /// </exception>
    /// <exception cref="TimeoutException">A <c>rabbitmqctl</c> command did not return within a minute.</exception>
    protected virtual async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        _shared = SharedTestContainers.IsEnabled && ShareContainer;

        if (ShareContainer && _OverridesConfigureContainer())
        {
            throw new InvalidOperationException(
                $"{GetType().Name} overrides ConfigureContainer, so it must also return false from ShareContainer: a shared broker keeps one configuration for every run."
            );
        }

        var image = Image;
        var sharedName = _shared
            ? SharedTestContainers.ContainerName("rabbitmq", image, RabbitMqBuilder.DefaultUsername)
            : null;
        _container = await SharedTestContainers
            .StartAsync(
                sharedName,
                () => _Build(image, sharedName),
                async (container, ct) =>
                {
                    _container = container;

                    try
                    {
                        await PortCheck.VerifyAsync(container, allowRestart: !_shared, ct).ConfigureAwait(false);
                        await _WaitUntilBrokerAnswersAsync(container, ct).ConfigureAwait(false);

                        if (_shared)
                        {
                            // A client that leaves out the virtual host lands in the default one, where every run would meet every
                            // other run's exchanges. Refuse it there, so a connection that forgot VirtualHost fails at once instead of
                            // sharing state.
                            await RabbitMqCtl
                                .ExecAsync(container, ["clear_permissions", "-p", "/", UserName], ct)
                                .ConfigureAwait(false);
                        }

                        _ownership = await RabbitMqVirtualHostOwnership
                            .CreateAsync(container, (ushort)Port, UserName, Password, ct)
                            .ConfigureAwait(false);
                    }
                    catch
                    {
                        _container = null;
                        throw;
                    }
                },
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

    /// <summary>
    /// Deletes the fixture's virtual host on a shared container, which stays running for the next fixture, or removes a
    /// private container, virtual host and all.
    /// </summary>
    /// <remarks>A shared container is left running for the next fixture; disposing it would stop it under every other run.</remarks>
    /// <exception cref="TimeoutException">The shared broker did not delete the virtual host within a minute.</exception>
    protected virtual async ValueTask DisposeAsyncCore()
    {
        if (_ownership is not null)
        {
            // Removing a private container deletes its virtual host anyway, so its fixture skips the delete, the one
            // teardown step that runs a command in the container.
            if (_shared)
            {
                await _ownership.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                await _ownership.ReleaseLeaseAsync().ConfigureAwait(false);
            }
        }

        if (_container is not null && !_shared)
        {
            await _container.DisposeAsync().ConfigureAwait(false);
        }
    }

    // The log-based wait can pass on a restarted broker before the rabbit app runs, and every rabbitmqctl command
    // fails until it does. `rabbitmqctl await_startup` returns at once with an error while the node itself is still
    // booting, so poll a cheap command instead.
    private static Task _WaitUntilBrokerAnswersAsync(RabbitMqContainer container, CancellationToken cancellationToken)
    {
        return WaitUntilBrokerAnswersAsync(container, cancellationToken);
    }

    internal static async Task WaitUntilBrokerAnswersAsync(
        IContainer container,
        CancellationToken cancellationToken,
        TimeProvider? timeProvider = null,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null
    )
    {
        var clock = timeProvider ?? TimeProvider.System;
        var limit = timeout ?? TimeSpan.FromMinutes(2);
        var delay = pollInterval ?? TimeSpan.FromMilliseconds(500);
        var started = clock.GetTimestamp();

        while (true)
        {
            string failure;

            try
            {
                // A poll that stalls counts as one that failed, so the deadline below still ends the wait.
                var result = await ContainerExec
                    .ExecAsync(container, ["rabbitmqctl", "list_vhosts", "-q"], _PollTimeout, cancellationToken)
                    .ConfigureAwait(false);

                if (result.ExitCode == 0)
                {
                    return;
                }

                failure = result.Stderr;
            }
            catch (TimeoutException exception)
            {
                failure = exception.Message;
            }

            if (clock.GetElapsedTime(started) >= limit)
            {
                throw new InvalidOperationException($"The RabbitMQ broker did not start answering: {failure}");
            }

            if (delay > TimeSpan.Zero)
            {
#pragma warning disable MA0166 // Broker polling waits real time; tests pass TimeSpan.Zero and drive the deadline through clock.
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
#pragma warning restore MA0166
            }
        }
    }

    private RabbitMqContainer _Build(string image, string? sharedName)
    {
        var builder = new RabbitMqBuilder(image);

        builder = sharedName is not null
            ? SharedTestContainers.AsShared<RabbitMqBuilder, RabbitMqContainer>(builder, sharedName)
            : ConfigureContainer(builder);

        return builder.Build();
    }

    private bool _OverridesConfigureContainer()
    {
        var method = GetType()
            .GetMethod(
                nameof(ConfigureContainer),
                BindingFlags.Instance | BindingFlags.NonPublic,
                [typeof(RabbitMqBuilder)]
            );

        return method is not null && method.DeclaringType != typeof(HeadlessRabbitMqFixture);
    }
}
