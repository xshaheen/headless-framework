// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Data.Common;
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
