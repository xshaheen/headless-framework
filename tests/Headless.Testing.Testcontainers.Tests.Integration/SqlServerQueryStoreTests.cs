// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerOwnershipFixture>]
public sealed class SqlServerQueryStoreTests(SqlServerOwnershipFixture fixture) : TestBase
{
    private const string _Table = "QueryStoreProbe";

    [Fact]
    public async Task should_capture_a_statement_with_its_parameter_declarations_and_plan()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);

        try
        {
            await SqlServerQueryStore.EnableAsync(connection, AbortToken);
            await _SelectAsync(connection, $"/* before-keyword */ SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            await _SelectAsync(
                connection,
                $"SELECT /* after-keyword */ [Id] FROM [dbo].[{_Table}] WHERE [Id] > @Id ORDER BY [Id]"
            );

            var plans = await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken);

            plans.Should().HaveCount(2);
            plans
                .Should()
                .ContainSingle(plan => plan.QueryText.StartsWith("(@Id int)SELECT [Id]", StringComparison.Ordinal))
                .Which.QueryText.Should()
                .NotContain("before-keyword", "a comment before the first keyword is not part of the statement");
            plans.Should().ContainSingle(plan => plan.QueryText.Contains("after-keyword", StringComparison.Ordinal));
            plans.Select(plan => XDocument.Parse(plan.Plan).Root!.Name.LocalName).Should().AllBe("ShowPlanXML");
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }
    }

    [Fact]
    public async Task should_start_each_capture_empty_and_turn_the_store_off_once_disabled()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);

        try
        {
            await SqlServerQueryStore.EnableAsync(connection, AbortToken);
            await _SelectAsync(connection, $"SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            (await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken)).Should().ContainSingle();

            await SqlServerQueryStore.EnableAsync(connection, AbortToken);

            (await SqlServerQueryStore.ReadAsync(connection, $"[{_Table}]", AbortToken)).Should().BeEmpty();
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }

        (await _DesiredStateAsync(connection)).Should().Be(0, "0 is OFF");

        // A teardown may disable a store that is already off.
        await SqlServerQueryStore.DisableAsync(connection, AbortToken);
        (await _DesiredStateAsync(connection)).Should().Be(0);
    }

    [Fact]
    public async Task should_capture_the_first_statement_run_after_the_store_is_turned_on()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await _CreateTableAsync(connection);
        // A store just switched on records nothing for a moment. Without a wait, a few rounds in a hundred go unrecorded,
        // so enough rounds catch a missing wait on almost every run.
        const int rounds = 40;
        List<int> missed = [];

        try
        {
            for (var round = 0; round < rounds; round++)
            {
                await SqlServerQueryStore.DisableAsync(connection, AbortToken);
                await SqlServerQueryStore.EnableAsync(connection, AbortToken);
                var marker = $"first-after-enable-{round}";
                await _SelectAsync(connection, $"SELECT /* {marker} */ [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");

                if ((await SqlServerQueryStore.ReadAsync(connection, marker, AbortToken)).Count == 0)
                {
                    missed.Add(round);
                }
            }
        }
        finally
        {
            await SqlServerQueryStore.DisableAsync(connection, CancellationToken.None);
        }

        missed.Should().BeEmpty("EnableAsync returns only once the store records statements");
    }

    [Fact]
    public async Task should_turn_the_store_back_off_when_the_readiness_wait_runs_out()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);

        // A zero budget expires once the store is on and before any probe is recorded, the failure a slow server hits.
        var enable = async () => await SqlServerQueryStore.EnableAsync(connection, TimeSpan.Zero, AbortToken);

        await enable.Should().ThrowAsync<TimeoutException>();
        (await _DesiredStateAsync(connection)).Should().Be(0, "a failed enable must not leave the store capturing");
    }

    [Fact]
    public async Task should_surface_the_callers_cancellation_and_leave_the_store_off()
    {
        await using var connection = new SqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        var enable = async () => await SqlServerQueryStore.EnableAsync(connection, cancelled.Token);

        var thrown = await enable.Should().ThrowAsync<OperationCanceledException>();
        thrown.Which.CancellationToken.Should().Be(cancelled.Token);
        (await _DesiredStateAsync(connection)).Should().Be(0);
    }

    [Fact]
    public async Task should_surface_callers_cancellation_token_when_cancelled_during_readiness_wait()
    {
        var target = new SqlConnectionStringBuilder(fixture.ConnectionString);
        var parts = target.DataSource.Split(',');
        using var callerCts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
        await using var proxy = new CancelOnMarkerProxy(
            parts[0],
            int.Parse(parts[1], CultureInfo.InvariantCulture),
            Encoding.Unicode.GetBytes("sp_query_store_flush_db"),
            () => callerCts.Cancel()
        );

        var proxyConnectionString = new SqlConnectionStringBuilder(fixture.ConnectionString)
        {
            DataSource = $"{IPAddress.Loopback},{proxy.Port}",
            Encrypt = false,
            Pooling = false,
        }.ToString();

        await using var connection = new SqlConnection(proxyConnectionString);
        await connection.OpenAsync(AbortToken);

        var act = async () => await SqlServerQueryStore.EnableAsync(connection, callerCts.Token);

        var thrown = await act.Should().ThrowAsync<OperationCanceledException>();
        proxy.Triggered.Should().BeTrue();
        thrown.Which.CancellationToken.Should().Be(callerCts.Token);

        await using var check = new SqlConnection(fixture.ConnectionString);
        await check.OpenAsync(AbortToken);
        (await _DesiredStateAsync(check)).Should().Be(0);
    }

    private sealed class CancelOnMarkerProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _targetHost;
        private readonly int _targetPort;
        private readonly byte[] _marker;
        private readonly Action _onMatch;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _acceptLoop;
        private int _triggered;

        public CancelOnMarkerProxy(string targetHost, int targetPort, byte[] marker, Action onMatch)
        {
            _targetHost = targetHost;
            _targetPort = targetPort;
            _marker = marker;
            _onMatch = onMatch;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = _AcceptAsync();
        }

        public int Port { get; }

        public bool Triggered => Volatile.Read(ref _triggered) != 0;

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();

            try
            {
                await _acceptLoop;
            }
            catch (OperationCanceledException) { }
            catch (SocketException) { }

            _stop.Dispose();
        }

        private async Task _AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = _HandleAsync(client);
            }
        }

        private async Task _HandleAsync(TcpClient client)
        {
            using var ownedClient = client;
            using var upstream = new TcpClient();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);

            try
            {
                await upstream.ConnectAsync(_targetHost, _targetPort, linked.Token);
                await _RelayAsync(ownedClient, upstream, linked);
            }
            catch (OperationCanceledException)
            {
                // Proxy shutdown or peer direction ended.
            }
            catch (IOException)
            {
                // Connection closed or reset by peer.
            }
            catch (SocketException)
            {
                // Connection reset or aborted.
            }
            catch (ObjectDisposedException)
            {
                // Socket closed to abort the connection.
            }
        }

        private async Task _RelayAsync(TcpClient client, TcpClient upstream, CancellationTokenSource linked)
        {
            var clientStream = client.GetStream();
            var upstreamStream = upstream.GetStream();
            var c2s = _CopyClientToServerAsync(clientStream, upstreamStream, linked.Token);
            var s2c = upstreamStream.CopyToAsync(clientStream, linked.Token);

            try
            {
                _ = await Task.WhenAny(c2s, s2c);
            }
            finally
            {
                await linked.CancelAsync();
                await Task.WhenAll(c2s, s2c);
            }
        }

        private async Task _CopyClientToServerAsync(
            NetworkStream clientStream,
            NetworkStream upstreamStream,
            CancellationToken cancellationToken
        )
        {
            var buffer = new byte[4096];
            var tail = Array.Empty<byte>();

            while (!cancellationToken.IsCancellationRequested)
            {
                var read = await clientStream.ReadAsync(buffer, cancellationToken);

                if (read == 0)
                {
                    break;
                }

                var combined = new byte[tail.Length + read];
                Buffer.BlockCopy(tail, 0, combined, 0, tail.Length);
                Buffer.BlockCopy(buffer, 0, combined, tail.Length, read);

                if (combined.AsSpan().IndexOf(_marker) >= 0 && Interlocked.CompareExchange(ref _triggered, 1, 0) == 0)
                {
                    _onMatch();
                }

                await upstreamStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                var keep = Math.Min(combined.Length, _marker.Length - 1);
                tail = combined[^keep..];
            }
        }
    }

    [Fact]
    public async Task should_surface_the_callers_cancellation_from_read_and_disable()
    {
        try
        {
            await using (var setup = new SqlConnection(fixture.ConnectionString))
            {
                await setup.OpenAsync(AbortToken);
                await _CreateTableAsync(setup);
                await SqlServerQueryStore.EnableAsync(setup, AbortToken);
                await _SelectAsync(setup, $"SELECT [Id] FROM [dbo].[{_Table}] WHERE [Id] = @Id");
            }

            // Trigger mid-flight cancellation so SqlClient reports cancellation as SqlException or
            // InvalidOperationException rather than short-circuiting.
            var sawReadCancellation = false;

            for (var delayMs = 1; delayMs <= 20 && !sawReadCancellation; delayMs++)
            {
                await using var readConn = new SqlConnection(fixture.ConnectionString);
                await readConn.OpenAsync(AbortToken);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
                cts.CancelAfter(delayMs); // real-wait: mid-flight SqlClient cancellation must land while the server is executing

                try
                {
                    _ = await SqlServerQueryStore.ReadAsync(readConn, cancellationToken: cts.Token);
                }
                catch (OperationCanceledException)
                    when (cts.IsCancellationRequested && !AbortToken.IsCancellationRequested)
                {
                    sawReadCancellation = true;
                }
            }

            var sawDisableCancellation = false;

            for (var delayMs = 1; delayMs <= 20 && !sawDisableCancellation; delayMs++)
            {
                await using var disableConn = new SqlConnection(fixture.ConnectionString);
                await disableConn.OpenAsync(AbortToken);
                await SqlServerQueryStore.EnableAsync(disableConn, AbortToken);
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(AbortToken);
                cts.CancelAfter(delayMs); // real-wait: mid-flight SqlClient cancellation must land while the server is executing

                try
                {
                    await SqlServerQueryStore.DisableAsync(disableConn, cts.Token);
                }
                catch (OperationCanceledException)
                    when (cts.IsCancellationRequested && !AbortToken.IsCancellationRequested)
                {
                    sawDisableCancellation = true;
                }
            }

            sawReadCancellation
                .Should()
                .BeTrue("cancelling ReadAsync mid-flight must throw OperationCanceledException");
            sawDisableCancellation
                .Should()
                .BeTrue("cancelling DisableAsync mid-flight must throw OperationCanceledException");
        }
        finally
        {
            await using var cleanup = new SqlConnection(fixture.ConnectionString);
            await cleanup.OpenAsync(CancellationToken.None);
            await SqlServerQueryStore.DisableAsync(cleanup, CancellationToken.None);
        }
    }

    private static async Task _CreateTableAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            $"""
            DROP TABLE IF EXISTS [dbo].[{_Table}];
            CREATE TABLE [dbo].[{_Table}] ([Id] int NOT NULL PRIMARY KEY);
            INSERT INTO [dbo].[{_Table}] ([Id]) VALUES (1), (2), (3);
            """,
            connection
        );
        await command.ExecuteNonQueryAsync(AbortToken);
    }

    private static async Task _SelectAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection);
        command.Parameters.Add(new SqlParameter("@Id", SqlDbType.Int) { Value = 1 });
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        while (await reader.ReadAsync(AbortToken)) { }
    }

    private static async Task<int> _DesiredStateAsync(SqlConnection connection)
    {
        await using var command = new SqlCommand(
            "SELECT CAST(desired_state AS int) FROM sys.database_query_store_options;",
            connection
        );

        return (int)(await command.ExecuteScalarAsync(AbortToken))!;
    }
}
