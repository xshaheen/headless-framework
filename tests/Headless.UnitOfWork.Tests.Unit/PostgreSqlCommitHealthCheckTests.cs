// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using Headless.Testing.Tests;
using Headless.UnitOfWork.Internal;

namespace Tests;

public sealed class PostgreSqlCommitHealthCheckTests : TestBase
{
    [Fact]
    public void should_return_synchronously_completed_task_for_non_npgsql_transaction()
    {
        using var transaction = new StubTransaction();

        var verifyTask = PostgreSqlCommitHealthCheck.VerifyAsync(transaction, AbortToken);

        verifyTask.IsCompletedSuccessfully.Should().BeTrue();
        transaction.ConnectionReads.Should().Be(0);
    }

    [Fact]
    public void should_skip_command_execution_for_non_npgsql_transaction_synchronously()
    {
        using var transaction = new StubTransaction();

        PostgreSqlCommitHealthCheck.Verify(transaction);

        transaction.ConnectionReads.Should().Be(0);
    }

    [Theory]
    [InlineData(StubStatus.InTransactionBlock, true)]
    [InlineData(StubStatus.InFailedTransactionBlock, false)]
    [InlineData(StubStatus.Idle, false)]
    [InlineData(StubStatus.Pending, false)]
    public async Task should_trust_only_a_healthy_open_transaction_status(StubStatus status, bool healthy)
    {
        await using var connection = new StatusConnection(new StubConnector(status));

        PostgreSqlCommitHealthCheck.IsHealthy(connection).Should().Be(healthy);
    }

    [Fact]
    public async Task should_not_call_a_transaction_healthy_when_the_driver_reports_no_status()
    {
        await using var closed = new StatusConnection(connector: null);
        await using var unknownDriver = new StubConnection();

        PostgreSqlCommitHealthCheck.IsHealthy(closed).Should().BeFalse();
        PostgreSqlCommitHealthCheck.IsHealthy(unknownDriver).Should().BeFalse();
    }

    public enum StubStatus
    {
        Idle,
        InTransactionBlock,
        InFailedTransactionBlock,
        Pending,
    }

    private sealed class StubConnector(StubStatus status)
    {
        internal StubStatus TransactionStatus { get; } = status;
    }

    /// <summary>Keeps the transaction status where Npgsql does.</summary>
    private sealed class StatusConnection(StubConnector? connector) : StubConnection
    {
        internal StubConnector? Connector { get; } = connector;
    }

    private class StubConnection : DbConnection
    {
        [AllowNull]
        public override string ConnectionString { get; set; } = "";

        public override string Database => "";

        public override string DataSource => "";

        public override string ServerVersion => "";

        public override ConnectionState State => ConnectionState.Open;

        public override void ChangeDatabase(string databaseName) { }

        public override void Close() { }

        public override void Open() { }

        protected override DbTransaction BeginDbTransaction(IsolationLevel isolationLevel) =>
            throw new NotSupportedException();

        protected override DbCommand CreateDbCommand() => throw new NotSupportedException();
    }

    private sealed class StubTransaction : DbTransaction
    {
        public int ConnectionReads { get; private set; }

        public override IsolationLevel IsolationLevel => IsolationLevel.ReadCommitted;

        protected override DbConnection? DbConnection
        {
            get
            {
                ConnectionReads++;
                return null;
            }
        }

        public override void Commit() { }

        public override void Rollback() { }
    }
}
