// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Sockets;
using System.Text;
using Headless.Testing.Testcontainers;
using Headless.Testing.Tests;
using Npgsql;

namespace Tests;

[CollectionDefinition(DisableParallelization = true)]
public sealed class PostgreSqlOwnershipFixture
    : HeadlessPostgreSqlFixture,
        ICollectionFixture<PostgreSqlOwnershipFixture>;

[Collection<PostgreSqlOwnershipFixture>]
public sealed class PostgreSqlDatabaseOwnershipTests(PostgreSqlOwnershipFixture fixture) : TestBase
{
    [Fact]
    public async Task should_connect_to_a_database_of_the_fixtures_own()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand("SELECT current_database();", connection);

        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(fixture.DatabaseName);
        fixture.DatabaseName.Should().MatchRegex("^hf_[0-9a-f]{12}$");
    }

    [Fact]
    public async Task should_create_an_empty_database_when_the_fixture_sets_no_template_key()
    {
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.tables WHERE table_schema NOT IN ('pg_catalog', 'information_schema');",
            connection
        );

        (await command.ExecuteScalarAsync(AbortToken)).Should().Be(0L);
    }

    [Fact]
    public async Task should_drop_every_owned_database_on_dispose_and_keep_the_others()
    {
        var other = await PostgreSqlDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
        var derived = TestDatabaseOwner.Derived(other.OwnerId, "extra");
        await other.CreateDatabaseAsync(derived, AbortToken);

        // A session left open in the database must not stop the drop.
        await using var lingering = new NpgsqlConnection(fixture.ConnectionStringFor(derived));
        await lingering.OpenAsync(AbortToken);

        await other.DisposeAsync();

        var databases = await _DatabasesAsync();
        databases.Should().NotContain([other.OwnerId, derived]);
        databases.Should().Contain(fixture.DatabaseName);
    }

    [Fact]
    public async Task should_sweep_the_databases_of_an_owner_whose_process_is_gone()
    {
        // A database with the owner naming but no session holding its lock is what a killed run leaves behind.
        var orphan = TestDatabaseOwner.NewId();
        await _ExecuteAsync($"CREATE DATABASE \"{orphan}\";");
        await _ExecuteAsync($"CREATE DATABASE \"{orphan}_extra\";");

        var next = await PostgreSqlDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
        await next.DisposeAsync();

        var databases = await _DatabasesAsync();
        databases.Should().NotContain([orphan, orphan + "_extra"]);
        databases.Should().Contain(fixture.DatabaseName, "a live owner keeps its databases through another's sweep");
    }

    [Fact]
    public async Task should_continue_sweeping_and_creating_database_when_one_dead_owner_cannot_be_dropped()
    {
        var stuckOrphan = TestDatabaseOwner.NewId();
        var droppableOrphan = TestDatabaseOwner.NewId();
        await _ExecuteAsync($"CREATE DATABASE \"{stuckOrphan}\";");
        await _ExecuteAsync($"ALTER DATABASE \"{stuckOrphan}\" WITH IS_TEMPLATE true;");
        await _ExecuteAsync($"CREATE DATABASE \"{droppableOrphan}\";");

        try
        {
            var next = await PostgreSqlDatabaseOwnership.CreateAsync(() => fixture.AdminConnectionString, AbortToken);
            var created = next.OwnerId;

            try
            {
                var databases = await _DatabasesAsync();
                databases.Should().Contain(created);
                databases.Should().NotContain(droppableOrphan);
                databases.Should().Contain(stuckOrphan);
            }
            finally
            {
                await next.DisposeAsync();
            }
        }
        finally
        {
            await _ExecuteAsync($"ALTER DATABASE \"{stuckOrphan}\" WITH IS_TEMPLATE false;");
            await _ExecuteAsync($"DROP DATABASE IF EXISTS \"{stuckOrphan}\" WITH (FORCE);");
            await _ExecuteAsync($"DROP DATABASE IF EXISTS \"{droppableOrphan}\" WITH (FORCE);");
        }
    }

    [Fact]
    public async Task should_drop_remaining_dead_owner_databases_after_a_connection_breaking_drop_failure()
    {
        var orphan = TestDatabaseOwner.NewId();
        var orphanExtra = TestDatabaseOwner.Derived(orphan, "extra");
        await _ExecuteAsync($"CREATE DATABASE \"{orphan}\";");
        await _ExecuteAsync($"CREATE DATABASE \"{orphanExtra}\";");

        var targetBuilder = new NpgsqlConnectionStringBuilder(fixture.AdminConnectionString);
        await using var proxy = new DropKillingProxy(
            targetBuilder.Host!,
            targetBuilder.Port,
            $"DROP DATABASE IF EXISTS \"{orphan}"
        );
        var proxyConnectionString = new NpgsqlConnectionStringBuilder(fixture.AdminConnectionString)
        {
            Host = IPAddress.Loopback.ToString(),
            Port = proxy.Port,
            SslMode = SslMode.Disable,
        }.ToString();

        try
        {
            var next = await PostgreSqlDatabaseOwnership.CreateAsync(() => proxyConnectionString, AbortToken);

            try
            {
                proxy.KilledDrops.Should().Be(1);
                var databases = await _DatabasesAsync();
                databases.Should().Contain(next.OwnerId);

                var remainingOrphans = new[] { orphan, orphanExtra }.Where(databases.Contains).ToList();
                remainingOrphans
                    .Should()
                    .ContainSingle(
                        "only the database whose drop broke the connection should remain; the other must be dropped on a fresh connection"
                    );
            }
            finally
            {
                await next.DisposeAsync();
            }
        }
        finally
        {
            await _ExecuteAsync($"DROP DATABASE IF EXISTS \"{orphan}\" WITH (FORCE);");
            await _ExecuteAsync($"DROP DATABASE IF EXISTS \"{orphanExtra}\" WITH (FORCE);");
        }
    }

    private sealed class DropKillingProxy : IAsyncDisposable
    {
        private readonly byte[] _dropMarker;
        private readonly TcpListener _listener;
        private readonly string _targetHost;
        private readonly int _targetPort;
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _acceptLoop;
        private int _killedDrops;

        public DropKillingProxy(string targetHost, int targetPort, string dropMarker)
        {
            _dropMarker = Encoding.UTF8.GetBytes(dropMarker);
            _targetHost = targetHost;
            _targetPort = targetPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = _AcceptAsync();
        }

        public int Port { get; }

        public int KilledDrops => Volatile.Read(ref _killedDrops);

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
            var c2s = _CopyClientToServerAsync(client, upstream, clientStream, upstreamStream, linked.Token);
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
            TcpClient client,
            TcpClient upstream,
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

                if (
                    combined.AsSpan().IndexOf(_dropMarker) >= 0
                    && Interlocked.CompareExchange(ref _killedDrops, 1, 0) == 0
                )
                {
                    client.Close();
                    upstream.Close();
                    return;
                }

                await upstreamStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken);

                var keep = Math.Min(combined.Length, _dropMarker.Length - 1);
                tail = combined[^keep..];
            }
        }
    }

    private async Task<List<string>> _DatabasesAsync()
    {
        await using var connection = new NpgsqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
        await using var command = new NpgsqlCommand("SELECT datname FROM pg_database;", connection);
        await using var reader = await command.ExecuteReaderAsync(AbortToken);

        var names = new List<string>();

        while (await reader.ReadAsync(AbortToken))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private async Task _ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(fixture.AdminConnectionString);
        await connection.OpenAsync(AbortToken);
#pragma warning disable CA2100 // False positive: the statement names only a database this test generated.
        await using var command = new NpgsqlCommand(sql, connection);
#pragma warning restore CA2100
        await command.ExecuteNonQueryAsync(AbortToken);
    }
}
