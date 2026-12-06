// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Headless.Messaging;
using Headless.Messaging.Nats;
using Headless.Messaging.Transport;
using Headless.Testing.Testcontainers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Testcontainers.Nats;

namespace Tests;

[UsedImplicitly]
public sealed class NatsFixture : HeadlessNatsFixture
{
    private const int _ConnectionAttempts = 10;

    private static readonly byte[] _NatsConfig = Encoding.UTF8.GetBytes(
        """
        port: 4222
        monitor_port: 8222
        jetstream {}
        """
    );

    private NatsConnection? _connection;

    /// <summary>Gets the NATS connection string.</summary>
    public string ConnectionString => Container.GetConnectionString();

    protected override NatsBuilder Configure()
    {
        return base.Configure().WithResourceMapping(_NatsConfig, FilePath.Of("/etc/nats/nats-server.conf"));
    }

    protected override async ValueTask InitializeAsync()
    {
        await base.InitializeAsync();
        // Eagerly establish the shared connection to fail fast on startup issues
        await GetConnectionAsync();
    }

    /// <summary>
    /// Ensures a JetStream stream exists with a wildcard subject so publish tests succeed.
    /// </summary>
    public async Task EnsureStreamAsync(
        string streamName,
        string subjectWildcard,
        StreamConfigRetention retention = StreamConfigRetention.Limits
    )
    {
        var conn = await GetConnectionAsync();
        var js = new NatsJSContext(conn);

        try
        {
            _ = await js.GetStreamAsync(streamName);
            return;
        }
        catch (NatsJSApiException e) when (e.Error.Code == 404 || e.Error.ErrCode == 10059)
        {
            // Create below.
        }

        try
        {
            await js.CreateStreamAsync(
                new StreamConfig
                {
                    Name = streamName,
                    Subjects = [subjectWildcard],
                    Storage = StreamConfigStorage.Memory,
                    Retention = retention,
                }
            );
        }
        catch (NatsJSApiException e) when (e.Error.Code is 400 or 409)
        {
            _ = await js.GetStreamAsync(streamName);
        }
    }

    /// <summary>
    /// Creates the stream an operator manages outside this provider, which hosts bind: it captures
    /// every Queue subject under <see cref="OperatorMessageNamePrefix"/>, and keeps acknowledged messages, so a test can
    /// see what was published to it.
    /// </summary>
    public Task EnsureOperatorStreamAsync()
    {
        return EnsureStreamAsync(OperatorStreamName, OperatorStreamSubjects, StreamConfigRetention.Limits);
    }

    /// <summary>The stream an operator manages outside this provider, which hosts bind.</summary>
    public const string OperatorStreamName = "OPERATOR_RR";

    /// <summary>The subjects the operator stream captures: every Queue subject under the operator prefix.</summary>
    public const string OperatorStreamSubjects = "headless.queue." + OperatorMessageNamePrefix + ".>";

    /// <summary>The message name prefix that puts a host's subjects under the operator stream.</summary>
    public const string OperatorMessageNamePrefix = "operator";

    /// <summary>
    /// Returns, per stream on the server, the subjects matching <paramref name="subjectFilter"/> that the stream still
    /// stores, omitting streams that store none.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, IReadOnlyCollection<string>>> ListStoredSubjectsAsync(
        string subjectFilter,
        CancellationToken cancellationToken
    )
    {
        var js = new NatsJSContext(await GetConnectionAsync());
        var stored = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);

        await foreach (var stream in js.ListStreamsAsync(cancellationToken: cancellationToken))
        {
            var info = await js.GetStreamAsync(
                stream.Info.Config.Name!,
                new StreamInfoRequest { SubjectsFilter = subjectFilter },
                cancellationToken
            );

            if (info.Info.State.Subjects is { Count: > 0 } subjects)
            {
                stored[stream.Info.Config.Name!] = [.. subjects.Keys];
            }
        }

        return stored;
    }

    public async Task<NatsConnection> GetConnectionAsync()
    {
        if (_connection is not null)
        {
            return _connection;
        }

        var opts = NatsOpts.Default with { Url = ConnectionString, ConnectTimeout = TimeSpan.FromSeconds(30) };

        for (var attempt = 1; attempt <= _ConnectionAttempts; attempt++)
        {
            var connection = new NatsConnection(opts);

            try
            {
                await connection.ConnectAsync();
                _connection = connection;

                return connection;
            }
            catch (NatsException) when (attempt == _ConnectionAttempts)
            {
                await connection.DisposeAsync();
                throw;
            }
            catch (NatsException)
            {
                await connection.DisposeAsync();
                // real-wait: back-off while a freshly started broker container's listener comes up; a refused connection has no readiness event
                await Task.Delay(TimeSpan.FromMilliseconds(250 * attempt));
            }
        }

        throw new InvalidOperationException("NATS connection attempts were exhausted.");
    }

    public ValueTask<TransportConsumerConformanceSession> CreateConformanceSessionAsync(
        CancellationToken cancellationToken,
        string? streamName = null,
        string? destination = null,
        string? group = null,
        bool createReplacement = true,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Queue,
            streamName,
            destination,
            group,
            createReplacement,
            failEnvelopeBuild: false,
            cancellationToken,
            options: options
        );
    }

    /// <summary>
    /// Opens a queue session whose client only binds its stream and durable, as a registered subscription's client does,
    /// after creating them the way <c>resources provision</c> would. Its replacement provisions again before it binds, as
    /// a deploy that restores a deleted durable does.
    /// </summary>
    public ValueTask<TransportConsumerConformanceSession> CreateBindingConformanceSessionAsync(
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            ConnectionString,
            StreamConfigStorage.Memory,
            MessageLane.Queue,
            streamName: null,
            destination: null,
            group: null,
            createReplacement: true,
            failEnvelopeBuild: false,
            cancellationToken,
            provisionsTopology: false
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateBusSessionAsync(
        string streamName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Bus,
            streamName,
            destination,
            group,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    public ValueTask<TransportConsumerConformanceSession> CreateLaneSessionAsync(
        MessageLane lane,
        string streamName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            lane,
            streamName,
            destination,
            group,
            createReplacement: true,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    /// <summary>Opens a session whose consumer the production factory builds from <paramref name="endpoint"/>.</summary>
    public ValueTask<TransportConsumerConformanceSession> CreateEndpointSessionAsync(
        TransportConformanceEndpoint endpoint,
        string streamName,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            endpoint.Lane,
            streamName,
            endpoint.LogicalName,
            endpoint.SubscriptionName,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken,
            endpoint.ToRequest()
        );
    }

    /// <summary>Counts the client subscriptions the server holds on exactly <paramref name="subject"/>.</summary>
    public async Task<int> CountSubscriptionsAsync(string subject, CancellationToken cancellationToken)
    {
        using var http = new HttpClient();
        using var response = await http.GetAsync(
            new Uri($"{Container.GetManagementEndpoint().TrimEnd('/')}/connz?subs=1&limit=1024"),
            cancellationToken
        );
        response.EnsureSuccessStatusCode();

        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken),
            cancellationToken: cancellationToken
        );

        var count = 0;

        foreach (var connection in document.RootElement.GetProperty("connections").EnumerateArray())
        {
            if (!connection.TryGetProperty("subscriptions_list", out var subscriptions))
            {
                continue;
            }

            foreach (var subscription in subscriptions.EnumerateArray())
            {
                if (string.Equals(subscription.GetString(), subject, StringComparison.Ordinal))
                {
                    count++;
                }
            }
        }

        return count;
    }

    public ValueTask<TransportConsumerConformanceSession> CreateMalformedSessionAsync(
        string streamName,
        string destination,
        string group,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            MessageLane.Queue,
            streamName,
            destination,
            group,
            createReplacement: true,
            failEnvelopeBuild: true,
            cancellationToken
        );
    }

    /// <summary>
    /// Opens a queue session on the NATS at <paramref name="connectionString"/>, for a test that runs its own server
    /// rather than the collection's. The stream is file-backed so that it outlives a server restart, as a deployed
    /// stream does.
    /// </summary>
    public static ValueTask<TransportConsumerConformanceSession> CreateDurableConformanceSessionAsync(
        string connectionString,
        CancellationToken cancellationToken
    )
    {
        return _CreateConformanceSessionAsync(
            connectionString,
            StreamConfigStorage.File,
            MessageLane.Queue,
            streamName: null,
            destination: null,
            group: null,
            createReplacement: false,
            failEnvelopeBuild: false,
            cancellationToken
        );
    }

    private ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        MessageLane lane,
        string? streamName,
        string? destination,
        string? group,
        bool createReplacement,
        bool failEnvelopeBuild,
        CancellationToken cancellationToken,
        ConsumerClientRequest? request = null,
        TransportConformanceSessionOptions? options = null
    )
    {
        return _CreateConformanceSessionAsync(
            ConnectionString,
            StreamConfigStorage.Memory,
            lane,
            streamName,
            destination,
            group,
            createReplacement,
            failEnvelopeBuild,
            cancellationToken,
            request,
            options
        );
    }

    private static async ValueTask<TransportConsumerConformanceSession> _CreateConformanceSessionAsync(
        string connectionString,
        StreamConfigStorage storage,
        MessageLane lane,
        string? streamName,
        string? destination,
        string? group,
        bool createReplacement,
        bool failEnvelopeBuild,
        CancellationToken cancellationToken,
        ConsumerClientRequest? request = null,
        TransportConformanceSessionOptions? sessionOptions = null,
        bool provisionsTopology = true
    )
    {
        sessionOptions ??= new TransportConformanceSessionOptions();
        streamName ??= $"conf-{Guid.NewGuid():N}"[..29];
        destination ??= $"{streamName}.probe";
        group ??= $"group-{Guid.NewGuid():N}"[..30];

        if (!provisionsTopology)
        {
            // The deploy step: a provisioning client creates the stream and binds the durable once it is ready, and the
            // durable outlives the client.
            await using var deploy = await _CreateConformanceSessionAsync(
                connectionString,
                storage,
                lane,
                streamName,
                destination,
                group,
                createReplacement: false,
                failEnvelopeBuild,
                cancellationToken,
                request,
                sessionOptions
            );
            await deploy.StartAsync(cancellationToken: cancellationToken);
        }

        var services = new ServiceCollection().BuildServiceProvider();
        var natsOptions = new NatsMessagingOptions
        {
            Servers = connectionString,
            StreamOptions = config =>
            {
                config.Storage = storage;

                // A stream's maximum age is how JetStream expires a message nobody consumed in time; the server refuses a
                // duplicate window longer than it.
                if (sessionOptions.TimeToLive is { } timeToLive)
                {
                    config.MaxAge = timeToLive;
                    config.DuplicateWindow = timeToLive;
                }
            },
            ConsumerOptions = config =>
            {
                config.AckWait = TimeSpan.FromSeconds(1);
                config.MaxDeliver = sessionOptions.DeliveryLimit ?? 5;
            },
        };

        // A destination outside the session's stream key (an endpoint's own logical name) is declared on a stream named
        // after the session, so the sessions of one scenario share a stream and never touch another scenario's.
        if (!destination.StartsWith(streamName + ".", StringComparison.Ordinal))
        {
            var subject = NatsPhysicalAddress.Subject("", lane, destination);
            natsOptions.Streams.Own(streamName, stream => stream.Subjects(subject, subject + ".>"));
        }

        var options = Options.Create(natsOptions);
        if (failEnvelopeBuild)
        {
            options.Value.CustomHeadersBuilder = static (_, _, _) =>
                [new KeyValuePair<string, string>(Headers.MessageId, string.Empty)];
        }
        else if (sessionOptions.HeaderBuilder is { } headerBuilder)
        {
            options.Value.CustomHeadersBuilder = (_, natsHeaders, _) =>
            {
                headerBuilder(
                    natsHeaders is not null && natsHeaders.TryGetValue(Headers.MessageId, out var messageId)
                        ? messageId.ToString()
                        : null
                );
                return [];
            };
        }
#pragma warning disable CA2000 // Ownership transfers to the returned conformance session or the catch cleanup path.
        var pool = new Headless.Messaging.Nats.NatsConnectionPool(
            NullLogger<Headless.Messaging.Nats.NatsConnectionPool>.Instance,
            options
        );
        var producer = new NatsTransport(
            NullLogger<NatsTransport>.Instance,
            pool,
            new Headless.Messaging.Nats.NatsStreamProvisioner(options),
            lane
        );
#pragma warning restore CA2000
        IConsumerClient? consumer = null;

        try
        {
            if (request is null)
            {
#pragma warning disable CA2000 // False positive: the client transfers to consumer, which the session or the catch disposes.
                var client = new NatsConsumerClient(
                    group,
                    sessionOptions.Concurrency,
                    options,
                    services,
                    lane: _ToMessageLane(lane),
                    // A session stands in for a deployed host and its topology at once, so the client creates it, unless
                    // the session provisioned the topology first and binds it as a registered subscription does.
                    provisionsTopology: provisionsTopology
                );
#pragma warning restore CA2000
                consumer = client;
                await client.ConnectAsync(cancellationToken);
            }
            else
            {
                consumer = await new NatsConsumerClientFactory(options, services).CreateAsync(
                    request with
                    {
                        ProvisionsTopology = provisionsTopology,
                    },
                    cancellationToken
                );
            }

            var topics = await consumer.FetchMessageNamesAsync([destination], cancellationToken);
            await consumer.SubscribeAsync(topics, cancellationToken);

            return new TransportConsumerConformanceSession(
                destination,
                producer,
                consumer,
                TimeSpan.FromMilliseconds(2_500),
                async () =>
                {
                    await pool.DisposeAsync();
                    await services.DisposeAsync();
                },
                createReplacementSession: createReplacement
                    ? replacementToken =>
                        _CreateConformanceSessionAsync(
                            connectionString,
                            storage,
                            lane,
                            streamName,
                            destination,
                            group,
                            createReplacement: false,
                            failEnvelopeBuild,
                            replacementToken,
                            sessionOptions: sessionOptions,
                            provisionsTopology: provisionsTopology
                        )
                    : null
            );
        }
        catch
        {
            if (consumer is not null)
            {
                await consumer.DisposeAsync();
            }

            await pool.DisposeAsync();
            await services.DisposeAsync();
            throw;
        }
    }

    private static MessageLane _ToMessageLane(MessageLane lane) =>
        lane switch
        {
            MessageLane.Bus => MessageLane.Bus,
            MessageLane.Queue => MessageLane.Queue,
            _ => throw new ArgumentOutOfRangeException(nameof(lane), lane, null),
        };

    protected override async ValueTask DisposeAsyncCore()
    {
        if (_connection is not null)
        {
            await _connection.DisposeAsync();
        }

        await base.DisposeAsyncCore();
    }
}

/// <summary>
/// Every suite that uses the collection's NATS server. They share its JetStream account, where a stream may not claim
/// a subject another stream holds and several suites use fixed stream names, so they run one at a time. Each instance
/// of <see cref="NatsFixture"/> starts a server of its own, so a second collection on it would start a second server
/// rather than share this one. The collection runs beside <see cref="NatsFaultCollection"/> and
/// <see cref="NatsConnectivityCollection"/>, whose tests never reach this server.
/// </summary>
[CollectionDefinition("Nats")]
public sealed class NatsCollection : ICollectionFixture<NatsFixture>;

/// <summary>
/// The fault suites, on a NATS server of their own. Each of their tests waits out a cut link or a restarted server
/// and the recovery after it, which no suite of <see cref="NatsCollection"/> has to queue behind once the two
/// collections hold separate servers.
/// </summary>
[CollectionDefinition("NatsFault")]
public sealed class NatsFaultCollection : ICollectionFixture<NatsFixture>;
