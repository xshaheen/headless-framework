// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Runtime.ExceptionServices;
using Consul;
using Headless.Checks;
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
    private int _disposed;

    public ConsulNodeDiscoveryProvider(ILoggerFactory logger, ConsulDiscoveryOptions options)
        : this(logger, options, _CreateClient(options)) { }

    internal ConsulNodeDiscoveryProvider(ILoggerFactory logger, ConsulDiscoveryOptions options, ConsulClient consul)
    {
        _logger = logger.CreateLogger<ConsulNodeDiscoveryProvider>();
        _options = options;
        _consul = consul;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _consul.Dispose();
        }
    }

    internal string ServiceId =>
        string.IsNullOrWhiteSpace(_options.NodeId) ? _options.NodeName ?? string.Empty : _options.NodeId;

    private static ConsulClient _CreateClient(ConsulDiscoveryOptions options)
    {
        return new ConsulClient(config =>
        {
            config.WaitTime = TimeSpan.FromSeconds(5);
            config.Address = BuildDiscoveryServerAddress(options);
        });
    }

    internal static Uri BuildDiscoveryServerAddress(ConsulDiscoveryOptions options)
    {
        var host = options.DiscoveryServerHostName;

        if (
            (
                host.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || host.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            ) && Uri.TryCreate(host, UriKind.Absolute, out var uri)
        )
        {
            var builder = new UriBuilder(uri);
            if (!_HasExplicitPort(host))
            {
                builder.Port = options.DiscoveryServerPort;
            }

            return builder.Uri;
        }

        return new UriBuilder(Uri.UriSchemeHttp, host, options.DiscoveryServerPort).Uri;
    }

    private static bool _HasExplicitPort(string rawUri)
    {
        var schemeEnd = rawUri.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd < 0)
        {
            return false;
        }

        var authorityStart = schemeEnd + 3;
        var authorityEnd = rawUri.IndexOfAny(['/', '?', '#'], authorityStart);
        var authority =
            authorityEnd < 0
                ? rawUri.AsSpan(authorityStart)
                : rawUri.AsSpan(authorityStart, authorityEnd - authorityStart);

        var atIndex = authority.LastIndexOf('@');
        if (atIndex >= 0)
        {
            authority = authority[(atIndex + 1)..];
        }

        if (authority.StartsWith("[", StringComparison.Ordinal))
        {
            var bracketEnd = authority.IndexOf(']');
            return bracketEnd >= 0 && authority[(bracketEnd + 1)..].StartsWith(":", StringComparison.Ordinal);
        }

        return authority.Contains(':');
    }

    public async Task<DashboardNode?> GetNodeAsync(
        string nodeName,
        string? ns = null,
        CancellationToken cancellationToken = default
    )
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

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
        catch (ObjectDisposedException)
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
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        try
        {
            var services = await _consul.Catalog.Services(cancellationToken).ConfigureAwait(false);
            if (services.Response is null)
            {
                return [];
            }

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

            var serviceNodes = new List<DashboardNode>?[matchingServices.Count];
            Exception? firstServiceFailure = null;
            var succeededServices = 0;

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
                        try
                        {
                            var serviceInfo = await _consul
                                .Catalog.Service(matchingServices[index], _MessagingTag, ct)
                                .ConfigureAwait(false);

                            serviceNodes[index] = serviceInfo.Response is null
                                ? []
                                : [.. serviceInfo.Response.Select(_BuildNode)];
                            Interlocked.Increment(ref succeededServices);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (ObjectDisposedException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            // Isolate individual service failures so one bad entry does not hide healthy peers.
                            _logger.LogConsulGetNodeException(ex, ex.Message);
                            LazyInitializer.EnsureInitialized(ref firstServiceFailure, () => ex);
                        }
                    }
                )
                .ConfigureAwait(false);

            if (succeededServices == 0 && firstServiceFailure is not null)
            {
                ExceptionDispatchInfo.Capture(firstServiceFailure).Throw();
            }

            var nodes = new List<DashboardNode>();
            foreach (var batch in serviceNodes)
            {
                if (batch is not null)
                {
                    nodes.AddRange(batch);
                }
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
            throw;
        }
    }

    public async Task RegisterNodeAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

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
                        ID = string.IsNullOrWhiteSpace(_options.NodeId) ? null : _options.NodeId,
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
            _logger.LogConsulNodeRegisterFailed(e);
            throw;
        }
    }

    internal async Task<bool> IsNodeRegisteredAsync(CancellationToken cancellationToken = default)
    {
        Ensure.NotDisposed(Volatile.Read(ref _disposed) != 0, this);

        var serviceId = ServiceId;
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return false;
        }

        var services = await _consul.Agent.Services(cancellationToken).ConfigureAwait(false);
        return services.Response?.ContainsKey(serviceId) == true;
    }

    internal async Task DeregisterNodeAsync(CancellationToken cancellationToken = default)
    {
        var serviceId = ServiceId;
        if (string.IsNullOrWhiteSpace(serviceId))
        {
            return;
        }

        try
        {
            var result = await _consul.Agent.ServiceDeregister(serviceId, cancellationToken).ConfigureAwait(false);

            if (result.StatusCode == HttpStatusCode.OK)
            {
                _logger.LogConsulNodeDeregisterSuccess();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogConsulNodeDeregisterFailed(e);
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

    [LoggerMessage(
        EventId = 6,
        EventName = "ConsulNodeRegisterFailed",
        Level = LogLevel.Error,
        Message = "Consul node registration failed"
    )]
    internal static partial void LogConsulNodeRegisterFailed(this ILogger logger, Exception exception);

    [LoggerMessage(
        EventId = 7,
        EventName = "ConsulNodeDeregisterSuccess",
        Level = LogLevel.Information,
        Message = "Consul node deregistered successfully"
    )]
    internal static partial void LogConsulNodeDeregisterSuccess(this ILogger logger);

    [LoggerMessage(
        EventId = 8,
        EventName = "ConsulNodeDeregisterFailed",
        Level = LogLevel.Warning,
        Message = "Consul node deregistration failed"
    )]
    internal static partial void LogConsulNodeDeregisterFailed(this ILogger logger, Exception exception);
}
