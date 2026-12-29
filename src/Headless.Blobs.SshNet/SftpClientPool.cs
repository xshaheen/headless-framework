// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Threading.Channels;
using Headless.Checks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet;

namespace Headless.Blobs.SshNet;

/// <summary>
/// Channel-based pool of <see cref="SftpClient"/> connections for concurrent SFTP operations.
/// </summary>
/// <remarks>
/// Uses <see cref="System.Threading.Channels.Channel{T}"/> for lock-free, async-first connection reuse
/// (Npgsql-style pooling). The pool creates new connections on demand up to
/// <see cref="SshBlobStorageOptions.MaxPoolSize"/> (for open read streams, up to
/// <see cref="SshBlobStorageOptions.MaxReadStreamConnections"/> in <see cref="ReadStreams"/>, and for uploads from a
/// network-backed source, up to <see cref="SshBlobStorageOptions.MaxUploadStreamConnections"/> in
/// <see cref="UploadStreams"/>) and validates each client before returning it to a caller.
/// Invalid or disconnected clients are disposed and replaced. Dispose the pool when the application shuts down
/// to close all open SSH connections.
/// </remarks>
internal sealed class SftpClientPool : IDisposable
{
    private readonly Channel<ISftpClient> _idle;
    private readonly SemaphoreSlim _maxConnections;
    private readonly SshBlobStorageOptions _options;
    private readonly ILogger<SftpClientPool> _logger;
    private readonly Func<ConnectionInfo, ISftpClient> _clientFactory;
    private readonly SftpClientPool? _readStreams;
    private readonly SftpClientPool? _uploadStreams;
    private readonly PrivateKeyFile? _privateKey;
    private volatile bool _disposed;

    public SftpClientPool(
        IOptions<SshBlobStorageOptions> options,
        ILogger<SftpClientPool> logger,
        Func<ConnectionInfo, ISftpClient>? clientFactory = null
    )
        : this(
            options.Value,
            options.Value.MaxPoolSize,
            logger,
            _ReadPrivateKey(options.Value),
            clientFactory ?? (static info => new SftpClient(info))
        )
    {
        _readStreams = new SftpClientPool(
            _options,
            _options.MaxReadStreamConnections,
            logger,
            _privateKey,
            _clientFactory
        );
        _uploadStreams = new SftpClientPool(
            _options,
            _options.MaxUploadStreamConnections,
            logger,
            _privateKey,
            _clientFactory
        );
    }

    private SftpClientPool(
        SshBlobStorageOptions options,
        int maxConnections,
        ILogger<SftpClientPool> logger,
        PrivateKeyFile? privateKey,
        Func<ConnectionInfo, ISftpClient> clientFactory
    )
    {
        _options = options;
        _logger = logger;
        _privateKey = privateKey;
        _clientFactory = clientFactory;
        _idle = Channel.CreateBounded<ISftpClient>(
            new BoundedChannelOptions(maxConnections)
            {
                SingleReader = false,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait,
            }
        );
        _maxConnections = new SemaphoreSlim(maxConnections, maxConnections);
    }

    /// <summary>
    /// The separate set of connections, bounded by <see cref="SshBlobStorageOptions.MaxReadStreamConnections"/>, that
    /// backs the streams <see cref="IBlobStorage.OpenReadStreamAsync"/> returns.
    /// </summary>
    /// <remarks>
    /// A returned stream keeps its connection until the caller disposes it, so its hold time is the reader's pace, not
    /// SFTP latency: a signed-URL download to a slow client holds it for the whole transfer. Serving those streams from
    /// this pool means slow readers wait on each other and never starve the store's own uploads, deletes, or info
    /// reads. Read-stream connections are disposed with the owning pool. On the read-stream pool itself this returns
    /// the same instance.
    /// </remarks>
    public SftpClientPool ReadStreams => _readStreams ?? this;

    /// <summary>
    /// The separate set of connections, bounded by <see cref="SshBlobStorageOptions.MaxUploadStreamConnections"/>, that
    /// backs uploads whose source is not a <see cref="MemoryStream"/>.
    /// </summary>
    /// <remarks>
    /// Such an upload reads its source while it writes, so its hold time is the sender's pace, not SFTP latency: a
    /// signed-URL upload from a slow client holds the connection for the whole transfer. A buffered request body reports
    /// <see cref="Stream.CanSeek"/> yet still reads from the network, so seekability does not mark a source as fast.
    /// Serving those uploads from this pool means slow senders wait on each other and never starve the store's deletes,
    /// listings, or info reads. On a sub-pool this returns the same instance.
    /// </remarks>
    public SftpClientPool UploadStreams => _uploadStreams ?? this;

    /// <summary>
    /// Acquires an SFTP client from the pool, reusing an idle connection when available or creating a new one.
    /// </summary>
    /// <param name="ct">Cancellation token. Passed to the connection semaphore and to the SSH handshake.</param>
    /// <returns>A connected <see cref="SftpClient"/>. The caller must return it via <see cref="ReleaseAsync"/> when done.</returns>
    /// <remarks>
    /// The pool is bounded (<see cref="SshBlobStorageOptions.MaxPoolSize"/> connections,
    /// <see cref="SshBlobStorageOptions.MaxReadStreamConnections"/> for <see cref="ReadStreams"/>, or
    /// <see cref="SshBlobStorageOptions.MaxUploadStreamConnections"/> for <see cref="UploadStreams"/>) and applies
    /// backpressure by design: there is no acquire timeout, so when every slot is in use this call blocks until a slot
    /// frees or <paramref name="ct"/> is cancelled. A slot is only ever returned by <see cref="ReleaseAsync"/> /
    /// <see cref="Release"/> — the store releases it when an operation finishes, and for
    /// <see cref="IBlobStorage.OpenReadStreamAsync"/> the returned stream owns its <see cref="ReadStreams"/> client until
    /// the caller disposes it. A caller that never disposes an <c>OpenReadStreamAsync</c> result therefore permanently
    /// leaks a read-stream slot; after <see cref="SshBlobStorageOptions.MaxReadStreamConnections"/> such leaks every
    /// later <c>OpenReadStreamAsync</c> blocks until its own cancellation fires, while other operations keep their own
    /// pool. Disposing acquired clients / download results is a caller responsibility; size both limits for peak
    /// concurrency and always pass a cancellation token.
    /// </remarks>
    /// <exception cref="ObjectDisposedException">Thrown when the pool has been disposed.</exception>
    /// <exception cref="Renci.SshNet.Common.SshConnectionException">Thrown when a new SSH connection cannot be established.</exception>
    public async ValueTask<ISftpClient> AcquireAsync(CancellationToken ct)
    {
        Ensure.NotDisposed(_disposed, this);

        // The semaphore counts checked-out clients; an idle client holds no slot. Every acquire therefore waits on the
        // semaphore first, and every release frees a slot after returning its client to the idle channel, which wakes
        // exactly one waiter with an idle client ready for it. Letting idle clients keep their slots instead would leave
        // a waiter parked on the semaphore while the client it needs sits idle, forever once nobody else acquires.
        // Total connections stay within the limit: a new one is only created when no idle client exists.
        await _maxConnections.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            while (_idle.Reader.TryRead(out var client))
            {
                if (_Validate(client))
                {
                    _logger.LogAcquiredPooledClient();
                    return client;
                }

                // Invalid pooled client: dispose it and create a replacement under the slot this call holds.
                _DisposeClient(client);
            }

            return await _CreateAndConnectAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            _ReleaseSlot();
            throw;
        }
    }

    /// <summary>
    /// Returns a client to the pool if it is still connected and the pool has capacity; otherwise disposes it.
    /// </summary>
    /// <param name="client">The client to return. Must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="client"/> is <see langword="null"/>.</exception>
    public ValueTask ReleaseAsync(ISftpClient client)
    {
        Release(client);

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Synchronously returns a client to the pool if it is still connected and the pool has capacity; otherwise disposes it.
    /// </summary>
    /// <param name="client">The client to return. Must not be <see langword="null"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="client"/> is <see langword="null"/>.</exception>
    public void Release(ISftpClient client)
    {
        Argument.IsNotNull(client);

        if (_disposed || !client.IsConnected)
        {
            _DisposeClient(client);
        }
        else if (!_idle.Writer.TryWrite(client))
        {
            // Pool full (or completed by a concurrent dispose), dispose excess
            _logger.LogPoolFullDisposingExcess();
            _DisposeClient(client);
        }
        else
        {
            _logger.LogReturnedClientToPool();
        }

        // Free the slot only after the client is back in the idle channel, so the waiter it wakes finds it there.
        _ReleaseSlot();
    }

    private void _ReleaseSlot()
    {
        try
        {
            _maxConnections.Release();
        }
        catch (ObjectDisposedException)
        {
            // The pool was disposed while this client was checked out, so there is no slot left to return. A stream
            // disposed during host shutdown lands here and must not throw out of its own Dispose.
        }
    }

    private async ValueTask<ISftpClient> _CreateAndConnectAsync(CancellationToken ct)
    {
        var connectionInfo = BuildConnectionInfo(_options, _privateKey);
        var client = _clientFactory(connectionInfo);

        try
        {
            _logger.LogCreatingConnection(connectionInfo.Host, connectionInfo.Port);

            await client.ConnectAsync(ct).ConfigureAwait(false);

            _logger.LogConnected(connectionInfo.Host, connectionInfo.Port, client.WorkingDirectory);

            return client;
        }
        catch
        {
            _DisposeClient(client);
            throw;
        }
    }

    // Reading the key consumes (and disposes) the option's stream, so it is read once, when the owning pool is created,
    // and every connection of every pool offers the same parsed key. Parsing it per connection would authenticate only
    // the first one.
    private static PrivateKeyFile? _ReadPrivateKey(SshBlobStorageOptions options)
    {
        return options.PrivateKey is null ? null : new PrivateKeyFile(options.PrivateKey, options.PrivateKeyPassPhrase);
    }

    internal static bool TryParseUserInfo(string userInfo, out string username, out string password)
    {
        username = string.Empty;
        password = string.Empty;

        if (string.IsNullOrEmpty(userInfo))
        {
            return false;
        }

        var separatorIndex = userInfo.IndexOf(':', StringComparison.Ordinal);
        var rawUsername = separatorIndex < 0 ? userInfo : userInfo[..separatorIndex];
        var rawPassword = separatorIndex < 0 ? string.Empty : userInfo[(separatorIndex + 1)..];

        var decodedUsername = Uri.UnescapeDataString(rawUsername);

        if (string.IsNullOrEmpty(decodedUsername))
        {
            return false;
        }

        username = decodedUsername;
        password = Uri.UnescapeDataString(rawPassword);

        return true;
    }

    internal static ConnectionInfo BuildConnectionInfo(SshBlobStorageOptions options, PrivateKeyFile? privateKey)
    {
        Argument.IsNotNull(options);

        if (
            !Uri.TryCreate(options.ConnectionString, UriKind.Absolute, out var uri)
            || !TryParseUserInfo(uri.UserInfo, out var username, out var password)
        )
        {
            throw new InvalidOperationException("Unable to parse connection string uri");
        }

        var port = uri.Port > 0 ? uri.Port : 22;

        var authenticationMethods = new List<AuthenticationMethod>();

        if (!string.IsNullOrEmpty(password))
        {
            authenticationMethods.Add(new PasswordAuthenticationMethod(username, password));
        }

        if (privateKey is not null)
        {
            authenticationMethods.Add(new PrivateKeyAuthenticationMethod(username, privateKey));
        }

        if (authenticationMethods.Count == 0)
        {
            if (!options.AllowNoneAuthentication)
            {
                throw new InvalidOperationException(
                    "SSH authentication requires a password in ConnectionString or a PrivateKey unless AllowNoneAuthentication is true."
                );
            }

            authenticationMethods.Add(new NoneAuthenticationMethod(username));
        }

        if (string.IsNullOrEmpty(options.Proxy))
        {
            return new ConnectionInfo(uri.Host, port, username, [.. authenticationMethods]);
        }

        if (
            !Uri.TryCreate(options.Proxy, UriKind.Absolute, out var proxyUri)
            || !TryParseUserInfo(proxyUri.UserInfo, out var proxyUsername, out var parsedProxyPassword)
        )
        {
            throw new InvalidOperationException("Unable to parse proxy uri");
        }

        var proxyPassword = string.IsNullOrEmpty(parsedProxyPassword) ? null : parsedProxyPassword;

        if (!TryResolveProxyType(proxyUri, options.ProxyType, out var proxyType))
        {
            throw new InvalidOperationException(
                $"Unsupported proxy URI scheme '{proxyUri.Scheme}'. Use http, https, socks4, socks4a, socks5, or socks5h, or specify ProxyType explicitly."
            );
        }

        var proxyPort =
            proxyUri.Port > 0
                ? proxyUri.Port
                : proxyType switch
                {
                    ProxyTypes.Socks4 or ProxyTypes.Socks5 => 1080,
                    ProxyTypes.Http => 80,
                    _ => throw new InvalidOperationException($"Unable to determine port for proxy type '{proxyType}'."),
                };

        return new ConnectionInfo(
            uri.Host,
            port,
            username,
            proxyType,
            proxyUri.Host,
            proxyPort,
            proxyUsername,
            proxyPassword,
            [.. authenticationMethods]
        );
    }

    internal static bool TryResolveProxyType(Uri proxyUri, ProxyTypes configuredType, out ProxyTypes proxyType)
    {
        if (configuredType is not ProxyTypes.None)
        {
            proxyType = configuredType;
            return true;
        }

        proxyType = proxyUri.Scheme switch
        {
            "http" or "https" => ProxyTypes.Http,
            "socks4" or "socks4a" => ProxyTypes.Socks4,
            "socks5" or "socks5h" => ProxyTypes.Socks5,
            _ => ProxyTypes.None,
        };

        return proxyType is not ProxyTypes.None;
    }

    private bool _Validate(ISftpClient client)
    {
        if (!client.IsConnected)
        {
            _logger.LogClientNotConnected();
            return false;
        }

        try
        {
            // Lightweight validation - check session is responsive
            _ = client.WorkingDirectory;
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogClientValidationFailed(ex);
            return false;
        }
    }

    private void _DisposeClient(ISftpClient client)
    {
        try
        {
            if (client.IsConnected)
            {
                _logger.LogDisconnectingClient(client.ConnectionInfo.Host, client.ConnectionInfo.Port);
                client.Disconnect();
            }
        }
        catch (Exception e)
        {
            _logger.LogErrorDisconnectingClient(e);
        }
        finally
        {
            client.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _idle.Writer.Complete();

        _logger.LogDisposingPool();

        while (_idle.Reader.TryRead(out var client))
        {
            _DisposeClient(client);
        }

        _maxConnections.Dispose();

        // Only the owning pool disposes its sub-pools and the key; the sub-pools share the key and have no sub-pools.
        if (_readStreams is not null)
        {
            _readStreams.Dispose();
            _uploadStreams?.Dispose();
            _privateKey?.Dispose();
        }

        _logger.LogPoolDisposed();
    }
}
