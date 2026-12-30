// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using DotNet.Testcontainers.Networks;
using Headless.Testing.Testcontainers;

namespace Tests;

/// <summary>
/// The Azure Service Bus emulator and the SQL Server it keeps its entities in, on a network of their own. The emulator
/// creates only the entities <c>Emulator/Config.json</c> declares, and recreates them, empty, on every start.
/// </summary>
internal sealed class AzureServiceBusEmulatorContainer : IAsyncDisposable
{
    // Pinned by the multi-arch index digest, like every image in Headless.Testing.Testcontainers.TestImages, which this
    // project does not reference. 2.0.1 fixed idle session links being dropped while a handler ran.
    private const string _EmulatorImage =
        "mcr.microsoft.com/azure-messaging/servicebus-emulator:2.0.1@sha256:5a96d893b245031740f7d46e0fe5ff282d24b78c4b7d761dd57590f3f010a9b3";

    // The same pins as TestImages.MsSqlServer and TestImages.AzureSqlEdge. SQL Server ships no arm64 image, so an arm64
    // host uses Azure SQL Edge, as HeadlessSqlServerFixture does.
    private const string _SqlServerImage =
        "mcr.microsoft.com/mssql/server:2022-CU19-ubuntu-22.04@sha256:147ee765ff1db3b86ce6ec05908e51fd0dab2feda5dd85b2721f28c77ca305eb";

    private const string _AzureSqlEdgeImage =
        "mcr.microsoft.com/azure-sql-edge:1.0.7@sha256:1dcc88d2d9e555d0addb0636648d0da033206978d7c5c4da044c904a0f06f58b";

    internal const int AmqpPort = 5672;
    internal const int ManagementPort = 5300;
    private const int _SqlPort = 1433;
    private const string _SqlAlias = "sql";

    // A throwaway password for a database that lives only as long as this container pair.
    private const string _SqlPassword = "Headless_Emulator#2026";

    private const string _ConfigPath = "/ServiceBus_Emulator/ConfigFiles/Config.json";

    private readonly INetwork _network;
    private readonly IContainer _sql;
    private readonly BrokerPortForwarder? _amqpForwarder;
    private readonly PublishedPortCheck _portCheck;

    private AzureServiceBusEmulatorContainer(
        INetwork network,
        IContainer sql,
        IContainer emulator,
        bool stableAmqpAddress,
        string identityQueue
    )
    {
        _network = network;
        _sql = sql;
        Emulator = emulator;
        IdentityQueue = identityQueue;
        _portCheck = new PublishedPortCheck([ManagementPort, AmqpPort], IdentityProbe(identityQueue));
        _amqpForwarder = stableAmqpAddress ? new BrokerPortForwarder(() => Emulator, AmqpPort) : null;
    }

    /// <summary>
    /// Gets the connection string for the emulator's AMQP endpoint. It names no management port, so a client built from
    /// it cannot provision entities. The provider only receives from the ones that exist, as it does at its defaults.
    /// </summary>
    public string ConnectionString { get; private set; } = string.Empty;

    /// <summary>Gets the Docker host port the emulator's AMQP endpoint is published on.</summary>
    internal int AmqpHostPort => Emulator.GetMappedPublicPort(AmqpPort);

    /// <summary>Gets the emulator container, for a check of its published ports.</summary>
    internal IContainer Emulator { get; }

    /// <summary>Gets the queue only this emulator's <c>Config.json</c> declares, which names it on its ports.</summary>
    internal string IdentityQueue { get; }

    /// <summary>
    /// Gets the connection string for the emulator's management endpoint, which a <c>ServiceBusAdministrationClient</c>
    /// uses to create and delete entities beyond the ones <c>Config.json</c> declares.
    /// </summary>
    public string AdministrationConnectionString =>
        $"Endpoint=sb://{Emulator.Hostname}:{Emulator.GetMappedPublicPort(ManagementPort).ToString(CultureInfo.InvariantCulture)};"
        + "SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";

    /// <summary>
    /// Starts SQL Server and then the emulator. Pass <paramref name="stableAmqpAddress"/> to reach AMQP through a
    /// <see cref="BrokerPortForwarder"/>, so a client keeps its address across <see cref="RestartAsync"/>; otherwise the
    /// connection string names the random port Docker published for the first start.
    /// </summary>
    /// <remarks>
    /// Both images start only with their license accepted. The caller must have the user's explicit opt-in before it
    /// calls this; the fixture checks it.
    /// </remarks>
    public static async Task<AzureServiceBusEmulatorContainer> StartAsync(
        bool stableAmqpAddress,
        CancellationToken cancellationToken
    )
    {
        var config = await File.ReadAllBytesAsync(
                Path.Combine(AppContext.BaseDirectory, "Emulator", "Config.json"),
                cancellationToken
            )
            .ConfigureAwait(false);
        var identityQueue = $"headless-identity-{Guid.NewGuid():N}";
        var sqlImage =
            RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? _AzureSqlEdgeImage : _SqlServerImage;

        var network = new NetworkBuilder().Build();
        var sql = new ContainerBuilder(sqlImage)
            .WithNetwork(network)
            .WithNetworkAliases(_SqlAlias)
            .WithEnvironment("ACCEPT_EULA", "Y")
            .WithEnvironment("MSSQL_SA_PASSWORD", _SqlPassword)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(_SqlPort))
            .Build();
        var emulator = new ContainerBuilder(_EmulatorImage)
            .WithNetwork(network)
            .WithResourceMapping(_WithIdentityQueue(config, identityQueue), FilePath.Of(_ConfigPath))
            .WithPortBinding(ManagementPort, assignRandomHostPort: true)
            .WithPortBinding(AmqpPort, assignRandomHostPort: true)
            .WithEnvironment("ACCEPT_EULA", "Y")
            .WithEnvironment("SQL_SERVER", _SqlAlias)
            .WithEnvironment("MSSQL_SA_PASSWORD", _SqlPassword)
            // Inside the container only: a health request through the published port never succeeds while another host
            // listener holds that port, so the start would stall before the port check could move the emulator.
            .WithWaitStrategy(
                Wait.ForUnixContainer()
                    // Bounded, because an emulator whose internal queue fails to start never logs this line.
                    .UntilMessageIsLogged("Emulator Service is Successfully Up!", wait =>
                        wait.WithTimeout(TimeSpan.FromMinutes(5))
                    )
            )
            .Build();

        var started = new AzureServiceBusEmulatorContainer(network, sql, emulator, stableAmqpAddress, identityQueue);

        try
        {
            await network.CreateAsync(cancellationToken).ConfigureAwait(false);
            await sql.StartAsync(cancellationToken).ConfigureAwait(false);
            await emulator.StartAsync(cancellationToken).ConfigureAwait(false);
            await started._portCheck.VerifyAsync(emulator, cancellationToken: cancellationToken).ConfigureAwait(false);
            started.ConnectionString = started._BuildConnectionString();
            return started;
        }
        catch
        {
            await started.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Stops and starts the emulator while SQL Server keeps running, the documented way to reset it. Messages are lost;
    /// the entities in <c>Config.json</c> come back.
    /// </summary>
    /// <remarks>
    /// The emulator can answer AMQP before it has recreated its entities, and a consumer told that its queue does not
    /// exist ends listening. A namespace that comes back from an outage never loses its entities, so clients stay cut off
    /// until the port check, which reads the container's own published port, finds the identity queue again.
    /// </remarks>
    public async Task RestartAsync(CancellationToken cancellationToken)
    {
        _amqpForwarder?.RefusesConnections = true;

        try
        {
            await Emulator.StopAsync(cancellationToken).ConfigureAwait(false);
            await _portCheck.StartAsync(Emulator, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _amqpForwarder?.RefusesConnections = false;
        }

        ConnectionString = _BuildConnectionString();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Emulator.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await _sql.DisposeAsync().ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    await _network.DisposeAsync().ConfigureAwait(false);
                }
                finally
                {
                    if (_amqpForwarder is not null)
                    {
                        await _amqpForwarder.DisposeAsync().ConfigureAwait(false);
                    }
                }
            }
        }
    }

    private string _BuildConnectionString()
    {
        return ConnectionStringFor(
            _amqpForwarder?.Address
                ?? $"{Emulator.Hostname}:{Emulator.GetMappedPublicPort(AmqpPort).ToString(CultureInfo.InvariantCulture)}"
        );
    }

    /// <summary>
    /// Builds an emulator connection string that reaches AMQP at <paramref name="address"/> (<c>host:port</c>), such as
    /// a proxy placed in front of the published port. The key is the emulator's documented development key; it guards
    /// nothing outside this container.
    /// </summary>
    internal static string ConnectionStringFor(string address)
    {
        return $"Endpoint=sb://{address};SharedAccessKeyName=RootManageSharedAccessKey;"
            + "SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true;";
    }

    // The image has no shell to read a value inside the container, so the identity is a queue only this container's
    // Config.json declares: another emulator on the port answers that it does not exist.
    private static byte[] _WithIdentityQueue(byte[] config, string identityQueue)
    {
        var root = JsonNode.Parse(config)?.AsObject() ?? throw new InvalidOperationException("Config.json is empty.");
        var queues = root["UserConfig"]?["Namespaces"]?[0]?["Queues"]?.AsArray()
            ?? throw new InvalidOperationException("Config.json declares no queues to copy.");

        var identity = queues[0]!.DeepClone();
        identity["Name"] = identityQueue;
        queues.Add(identity);

        return Encoding.UTF8.GetBytes(root.ToJsonString());
    }

    /// <summary>
    /// Names this emulator as the one whose <c>Config.json</c> declares <paramref name="identityQueue"/>, on the
    /// management port by its entry and on the AMQP port by a peek of it.
    /// </summary>
    internal static PublishedPortProbe IdentityProbe(string identityQueue)
    {
        return (container, containerPort, stream, cancellationToken) =>
            containerPort == ManagementPort
                ? _ProbeManagementAsync(identityQueue, stream, cancellationToken)
                : _ProbeAmqpAsync(identityQueue, container, containerPort, cancellationToken);
    }

    // Reads the identity queue's entry from the management endpoint over the probe's own connection.
    private static async Task<PublishedPortReply> _ProbeManagementAsync(
        string identityQueue,
        NetworkStream stream,
        CancellationToken cancellationToken
    )
    {
        var request =
            $"GET /{identityQueue}?api-version=2021-05 HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken).ConfigureAwait(false);

        var reply = await PublishedPortCheck
            .ReadReplyAsync(
                stream,
                static text =>
                    text.Contains("</entry>", StringComparison.Ordinal)
                    || text.Contains("</feed>", StringComparison.Ordinal),
                maxBytes: 64 * 1024,
                cancellationToken
            )
            .ConfigureAwait(false);

        return reply switch
        {
            null => PublishedPortReply.NotYet,
            _ when !reply.StartsWith("HTTP/1.1 ", StringComparison.Ordinal) => PublishedPortReply.AnotherListener,
            // A server error while the emulator still brings its entities up.
            _ when reply.StartsWith("HTTP/1.1 5", StringComparison.Ordinal) => PublishedPortReply.NotYet,
            _ when reply.Contains($"<title type=\"text\">{identityQueue}</title>", StringComparison.Ordinal) =>
                PublishedPortReply.Container,
            // Another emulator lists an empty feed for a queue it does not declare.
            _ => PublishedPortReply.AnotherListener,
        };
    }

    // AMQP needs SASL, an open, a session, and a link before a server says whether an entity exists, so this probe
    // dials its own connection with the client the tests use and peeks the identity queue.
    private static async Task<PublishedPortReply> _ProbeAmqpAsync(
        string identityQueue,
        IContainer container,
        int containerPort,
        CancellationToken cancellationToken
    )
    {
        var address =
            $"{container.Hostname}:{container.GetMappedPublicPort(containerPort).ToString(CultureInfo.InvariantCulture)}";
        var options = new ServiceBusClientOptions
        {
            RetryOptions = new ServiceBusRetryOptions { MaxRetries = 0, TryTimeout = TimeSpan.FromSeconds(5) },
        };

        await using var client = new ServiceBusClient(ConnectionStringFor(address), options);
        await using var receiver = client.CreateReceiver(identityQueue);

        try
        {
            _ = await receiver.PeekMessageAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
            return PublishedPortReply.Container;
        }
        catch (ServiceBusException e) when (e.Reason == ServiceBusFailureReason.MessagingEntityNotFound)
        {
            return PublishedPortReply.AnotherListener;
        }
        catch (Exception e) when (e is ServiceBusException or UnauthorizedAccessException)
        {
            // Not answering as an emulator yet; the check's answer budget tells a slow start from a lost port.
            return PublishedPortReply.NotYet;
        }
    }
}
