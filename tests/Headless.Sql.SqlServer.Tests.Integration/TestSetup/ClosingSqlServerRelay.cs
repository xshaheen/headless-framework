// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using Microsoft.Data.SqlClient;

namespace Tests.TestSetup;

/// <summary>
/// A loopback port that relays to a SQL Server until <see cref="CloseConnectionsAsync" />, and from then on accepts each
/// connection, reads the client's first packet, and closes it gracefully. A proxy whose server is gone does the same.
/// Reading first makes the close a FIN: closing over unread bytes would reset the connection, which the driver reports
/// with an I/O error.
/// </summary>
internal sealed class ClosingSqlServerRelay : IAsyncDisposable
{
    private readonly string _serverHost;
    private readonly int _serverPort;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationTokenSource _closing = new();
    private readonly ConcurrentBag<Task> _connections = [];
    private readonly Task _accepting;

    public ClosingSqlServerRelay(string connectionString)
    {
        var server = new SqlConnectionStringBuilder(connectionString).DataSource.Split(',');
        _serverHost = server[0];
        _serverPort = int.Parse(server[1], CultureInfo.InvariantCulture);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        DataSource = $"127.0.0.1,{port.ToString(CultureInfo.InvariantCulture)}";
        _accepting = _AcceptAsync();
    }

    /// <summary>Gets the address clients connect to, in the form a SQL Server connection string takes.</summary>
    public string DataSource { get; }

    /// <summary>Closes every relayed connection and relays none after it; completes once they are closed.</summary>
    public async Task CloseConnectionsAsync()
    {
        var relayed = _connections.ToArray();
        await _closing.CancelAsync();
        await Task.WhenAll(relayed);
    }

    public async ValueTask DisposeAsync()
    {
        await _stopping.CancelAsync();
        await _closing.CancelAsync();
        _listener.Dispose();
        await _accepting;
        await Task.WhenAll(_connections);
        _stopping.Dispose();
        _closing.Dispose();
    }

    private async Task _AcceptAsync()
    {
        while (!_stopping.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(_stopping.Token);
                _connections.Add(_ServeAsync(client));
            }
            catch (Exception e) when (e is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task _ServeAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                if (_closing.IsCancellationRequested)
                {
                    _ = await client.GetStream().ReadAsync(new byte[4096], _stopping.Token);
                    return;
                }

                using var server = new TcpClient();
                await server.ConnectAsync(_serverHost, _serverPort, _closing.Token);
                var toServer = client.GetStream().CopyToAsync(server.GetStream(), _closing.Token);
                var toClient = server.GetStream().CopyToAsync(client.GetStream(), _closing.Token);
                _ = await Task.WhenAny(toServer, toClient);
            }
#pragma warning disable ERP022 // Dropping the one connection is the whole handling: the test asserts what the client reports.
            catch (Exception e) when (e is OperationCanceledException or IOException or SocketException) { }
#pragma warning restore ERP022
        }
    }
}
