// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using Headless.Sql;
using Headless.Sql.SqlServer;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.SqlServer;

public sealed class SqlServerSharedConnectionStringTests : TestBase
{
    [Fact]
    public void should_return_registered_connection_string_when_sql_server_factory_is_registered()
    {
        // given
        const string connectionString = "Server=localhost;Database=shared";
        var services = new ServiceCollection();
        services.AddSqlServerSql(connectionString);
        using var provider = services.BuildServiceProvider();

        // when
        var result = provider.GetSqlServerConnectionString();

        // then
        result.Should().Be(connectionString);
    }

    [Fact]
    public void should_throw_naming_add_sql_server_sql_when_no_factory_is_registered()
    {
        // given
        using var provider = new ServiceCollection().BuildServiceProvider();

        // when
        var act = () => provider.GetSqlServerConnectionString();

        // then
        act.Should().Throw<InvalidOperationException>().WithMessage("*AddSqlServerSql(connectionString)*");
    }

    [Fact]
    public void should_throw_naming_add_sql_server_sql_when_postgresql_factory_is_registered()
    {
        // given
        var services = new ServiceCollection();
        services.AddPostgreSqlSql("Host=localhost;Database=shared");
        using var provider = services.BuildServiceProvider();

        // when
        var act = () => provider.GetSqlServerConnectionString();

        // then
        act.Should()
            .Throw<InvalidOperationException>()
            .WithMessage("*NpgsqlConnectionFactory*AddSqlServerSql(connectionString)*");
    }

    [Fact]
    public async Task should_register_concrete_sql_server_connection_factory_for_every_add_sql_server_sql_overload()
    {
        const string cs = "Server=localhost;Database=shared";

        var registrations = new Action<IServiceCollection>[]
        {
            s => s.AddSqlServerSql(cs),
            s => s.AddSqlServerSql(_ => cs),
        };

        foreach (var register in registrations)
        {
            var services = new ServiceCollection();
            register(services);
            await using var provider = services.BuildServiceProvider();

            var concrete = provider.GetRequiredService<SqlServerConnectionFactory>();
            var abstraction = provider.GetRequiredService<ISqlConnectionFactory>();
            abstraction.Should().BeSameAs(concrete);
        }
    }

    [Fact]
    public async Task should_dispose_sql_connection_when_open_async_fails()
    {
        // given — observe the real SqlConnection instance created inside SqlServerConnectionFactory via SqlClient's DiagnosticListener
        var marker = $"headless-dispose-probe-{Guid.NewGuid():N}";
        var connectionString =
            $"Server=127.0.0.1,1;Database={marker};User ID=sa;Password=unused;Encrypt=False;TrustServerCertificate=True;Connect Timeout=1";
        var factory = new SqlServerConnectionFactory(connectionString);
        SqlConnection? created = null;
        var disposed = false;

        using var observer = new ListenerObserver("SqlClientDiagnosticListener", payload =>
        {
            if (
                string.Equals(
                    payload.Key,
                    "Microsoft.Data.SqlClient.WriteConnectionOpenBefore",
                    StringComparison.Ordinal
                )
                && payload.Value?.GetType().GetProperty("Connection")?.GetValue(payload.Value) is SqlConnection conn
                && conn.ConnectionString.Contains(marker, StringComparison.Ordinal)
            )
            {
                created = conn;
                conn.Disposed += (_, _) => disposed = true;
            }
        });
        using var listenerSubscription = DiagnosticListener.AllListeners.Subscribe(observer);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // when
        var act = () => factory.CreateNewConnectionAsync(cts.Token).AsTask();

        // then
        await act.Should().ThrowAsync<Exception>();
        created.Should().NotBeNull("SqlClient should emit WriteConnectionOpenBefore for the created connection");
        disposed.Should().BeTrue("a connection that failed to open must be disposed before rethrowing");
    }

    private sealed class ListenerObserver(string targetListenerName, Action<KeyValuePair<string, object?>> onEvent)
        : IObserver<DiagnosticListener>,
            IDisposable
    {
        private readonly Lock _gate = new();
        private readonly List<IDisposable> _subscriptions = [];
        private bool _disposed;

        public void OnCompleted() { }

        public void OnError(Exception error) { }

        public void OnNext(DiagnosticListener value)
        {
            if (!string.Equals(value.Name, targetListenerName, StringComparison.Ordinal))
            {
                return;
            }

            var subscription = value.Subscribe(new EventObserver(onEvent));

            lock (_gate)
            {
                if (_disposed)
                {
                    subscription.Dispose();
                    return;
                }

                _subscriptions.Add(subscription);
            }
        }

        public void Dispose()
        {
            List<IDisposable> toDispose;

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                toDispose = [.. _subscriptions];
                _subscriptions.Clear();
            }

            foreach (var subscription in toDispose)
            {
                subscription.Dispose();
            }
        }

        private sealed class EventObserver(Action<KeyValuePair<string, object?>> onEvent)
            : IObserver<KeyValuePair<string, object?>>
        {
            public void OnCompleted() { }

            public void OnError(Exception error) { }

            public void OnNext(KeyValuePair<string, object?> value) => onEvent(value);
        }
    }
}
