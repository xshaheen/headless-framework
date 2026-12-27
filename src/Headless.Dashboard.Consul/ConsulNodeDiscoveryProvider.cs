// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using Consul;
using Microsoft.Extensions.Logging;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Headless.Dashboard.Consul;

/// <summary>
/// Consul-backed implementation of <see cref="INodeDiscoveryProvider"/>.
/// Queries the Consul catalog for services tagged <c>messaging</c> to discover peer dashboard nodes,
/// and registers the current node so peers can discover it.
/// </summary>
public sealed class ConsulNodeDiscoveryProvider : INodeDiscoveryProvider, IDisposable
{
    private const string _MessagingTag = "messaging";
    private const int _MaxConcurrentServiceQueries = 8;

    private readonly ILogger<ConsulNodeDiscoveryProvider> _logger;
    private readonly ConsulDiscoveryOptions _options;

    // One client for the provider's lifetime: each ConsulClient owns an HttpClient and its handler, so a client per
    // call opens new sockets on every discovery read.
    private readonly ConsulClient _consul;

    public ConsulNodeDiscoveryProvider(ILoggerFactory logger, ConsulDiscoveryOptions options)
        : this(logger, options, _CreateClient(options)) { }

    internal ConsulNodeDiscoveryProvider(ILoggerFactory logger, ConsulDiscoveryOptions options, ConsulClient consul)
    {
        _logger = logger.CreateLogger<ConsulNodeDiscoveryProvider>();
        _options = options;
        _consul = consul;
    }

    /// <inheritdoc />
    public void Dispose() => _consul.Dispose();

    private static ConsulClient _CreateClient(ConsulDiscoveryOptions options)
    {
        return new ConsulClient(config =>
        {
            config.WaitTime = TimeSpan.FromSeconds(5);
            config.Address = new UriBuilder(
                Uri.UriSchemeHttp,
                options.DiscoveryServerHostName,
                options.DiscoveryServerPort
            ).Uri;
        });
    }

    public async Task<DashboardNode?> GetNodeAsync(
        string nodeName,
        string? ns = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var serviceCatalog = await _consul
                .Catalog.Service(nodeName, _MessagingTag, cancellationToken)
                .ConfigureAwait(false);

            if (serviceCatalog.StatusCode == HttpStatusCode.OK)
            {
                return serviceCatalog.Response.Select(_BuildNode).FirstOrDefault();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogConsulGetNodeException(e, e.Message);
        }

        return null;
    }

    public async Task<IList<DashboardNode>> GetNodesAsync(
        string? ns = null,
        CancellationToken cancellationToken = default
    )
    {
        try
        {
            var services = await _consul.Catalog.Services(cancellationToken).ConfigureAwait(false);

            // The catalog listing already carries each service's tags, so a service without the messaging tag
            // is skipped here instead of costing one round trip that returns nothing. Consul's own tag filter
            // ignores case, and nodes register the tag as "Messaging", so this match ignores case too.
            var matchingServices = new List<string>();
            foreach (var service in services.Response)
            {
                if (service.Value.Contains(_MessagingTag, StringComparer.OrdinalIgnoreCase))
                {
                    matchingServices.Add(service.Key);
                }
            }

            if (matchingServices.Count == 0)
            {
                return [];
            }

            var serviceNodes = new List<DashboardNode>[matchingServices.Count];

            await Parallel
                .ForEachAsync(
                    Enumerable.Range(0, matchingServices.Count),
                    new ParallelOptions
                    {
                        MaxDegreeOfParallelism = Math.Min(_MaxConcurrentServiceQueries, matchingServices.Count),
                        CancellationToken = cancellationToken,
                    },
                    async (index, ct) =>
                    {
                        var serviceInfo = await _consul
                            .Catalog.Service(matchingServices[index], _MessagingTag, ct)
                            .ConfigureAwait(false);

                        serviceNodes[index] = [.. serviceInfo.Response.Select(_BuildNode)];
                    }
                )
                .ConfigureAwait(false);

            var nodes = new List<DashboardNode>();
            foreach (var batch in serviceNodes)
            {
                nodes.AddRange(batch);
            }

            return nodes;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogConsulGetNodesException(ex.Message, ex.InnerException?.Message);
            return [];
        }
    }

    public async Task RegisterNodeAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            // A TCP check for either scheme: the unified dashboard serves no anonymous health route, and an HTTP
            // check against an authenticated one would fail and deregister the node.
            var healthCheck = new AgentServiceCheck
            {
                DeregisterCriticalServiceAfter = TimeSpan.FromSeconds(30),
                Interval = TimeSpan.FromSeconds(10),
                Status = HealthStatus.Passing,
                TCP = _FormatTcpTarget(_options.CurrentNodeHostName, _options.CurrentNodePort),
            };

            var tags = new[] { "Headless", "Messaging", "Client", "Dashboard" };
            if (_options.CustomTags is { Length: > 0 })
            {
                tags = [.. tags.Union(_options.CustomTags, StringComparer.Ordinal)];
            }

            var result = await _consul
                .Agent.ServiceRegister(
                    new AgentServiceRegistration
                    {
                        ID = _options.NodeId,
                        Name = _options.NodeName,
                        Address = _options.CurrentNodeHostName,
                        Port = _options.CurrentNodePort,
                        Tags = tags,
                        Check = healthCheck,
                    },
                    cancellationToken
                )
                .ConfigureAwait(false);

            if (result.StatusCode == HttpStatusCode.OK)
            {
                _logger.LogConsulNodeRegisterSuccess();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogConsulGetNodesException(e.Message, e.InnerException?.Message);
        }
    }

    private DashboardNode _BuildNode(CatalogService info)
    {
        var host = string.IsNullOrWhiteSpace(info.ServiceAddress) ? info.Address : info.ServiceAddress;

        return new DashboardNode
        {
            Id = info.ServiceID,
            Name = info.ServiceName,
            Address = _BuildAddress(_options.Scheme, host),
            Port = info.ServicePort,
            Tags = string.Join(", ", info.ServiceTags),
        };
    }

    private static string _BuildAddress(string scheme, string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return string.Empty;
        }

        try
        {
            // UriBuilder brackets IPv6 literals so the resulting address is a valid absolute URI.
            return new UriBuilder(scheme, host).Uri.GetLeftPart(UriPartial.Authority);
        }
        catch (Exception e) when (e is UriFormatException or ArgumentException)
        {
            // One malformed service must not hide the others: the peer directory names the node without an address.
            return string.Empty;
        }
    }

    private static string _FormatTcpTarget(string host, int port)
    {
        var formattedHost = new UriBuilder(Uri.UriSchemeHttp, host).Uri.Host;

        return string.Create(CultureInfo.InvariantCulture, $"{formattedHost}:{port}");
    }
}

internal static partial class ConsulNodeDiscoveryProviderLog
{
    [LoggerMessage(
        EventId = 3,
        EventName = "ConsulGetNodeException",
        Level = LogLevel.Error,
        Message = "Consul get node failed: {Message}"
    )]
    internal static partial void LogConsulGetNodeException(this ILogger logger, Exception exception, string message);

    [LoggerMessage(
        EventId = 4,
        EventName = "ConsulGetNodesException",
        Level = LogLevel.Error,
        Message = "Consul get nodes failed: {Message}, inner: {InnerExceptionMessage}"
    )]
    internal static partial void LogConsulGetNodesException(
        this ILogger logger,
        string? message,
        string? innerExceptionMessage
    );

    [LoggerMessage(
        EventId = 5,
        EventName = "ConsulNodeRegisterSuccess",
        Level = LogLevel.Information,
        Message = "Consul node registered successfully"
    )]
    internal static partial void LogConsulNodeRegisterSuccess(this ILogger logger);
}
