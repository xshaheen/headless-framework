// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using Headless.Jobs;
using Headless.UnitOfWork;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>Runs the coordinated atomic-enqueue conformance suite against Postgres.</summary>
[Collection<PostgreSqlJobsCoordinationFixture>]
public sealed class PostgreSqlEnqueueAtomicityTests(PostgreSqlJobsCoordinationFixture fixture)
    : JobsEnqueueAtomicityConformanceTests<PostgreSqlJobsCoordinationFixture>(fixture)
{
    [Fact]
    public async Task enlisted_schedule_rejects_directly_committed_npgsql_transaction_before_middleware()
    {
        var ct = AbortToken;
        var middlewareProbe = new JobsScheduleMiddlewareProbe();

        await Fixture.ResetDatabaseAsync(ct);
        using var host = Fixture.BuildCoordinatedEnqueueHost<JobsDbContext>(
            "pg-completed-tx",
            configureServices: services => services.AddSingleton(middlewareProbe)
        );
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync<JobsDbContext>(host, ct);
        await host.StartAsync(ct);

        try
        {
            var factory = host.Services.GetRequiredService<IUnitOfWorkFactory>();
            await using var connection = new NpgsqlConnection(Fixture.ConnectionString);
            await connection.OpenAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await using var unitOfWork = factory.Enlist(connection, transaction);
            var resource = unitOfWork.Resource.Should().BeAssignableTo<IRelationalUnitOfWorkResource>().Subject;

            // Commit the underlying NpgsqlTransaction directly: Npgsql keeps Connection open and Transaction.Connection
            // populated after commit, leaving IsTransactionCompleted as the only live signal.
            await transaction.CommitAsync(ct);
            resource.Connection.State.Should().Be(ConnectionState.Open);
            resource.Transaction.Connection.Should().BeSameAs(resource.Connection);
            resource.IsTransactionCompleted.Should().BeTrue();

            var viaJobs = () => unitOfWork.Jobs.EnqueueAsync<CoordinatedJob>(ct);
            var viaTime = () =>
                unitOfWork
                    .TimeJobs<TimeJobEntity>()
                    .AddAsync(
                        new TimeJobEntity
                        {
                            Id = Guid.NewGuid(),
                            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                            ScheduledAt = FixedInstants.FarFuture,
                        },
                        ct
                    );
            var viaCron = () =>
                unitOfWork
                    .CronJobs<CronJobEntity>()
                    .AddAsync(
                        new CronJobEntity
                        {
                            Id = Guid.NewGuid(),
                            Function = JobsCoordinationFixtureExtensions.CoordinatedFunctionName,
                            Expression = "0 0 * * *",
                        },
                        ct
                    );

            await viaJobs.Should().ThrowAsync<InvalidOperationException>().WithMessage("*completed*");
            await viaTime.Should().ThrowAsync<InvalidOperationException>().WithMessage("*completed*");
            await viaCron.Should().ThrowAsync<InvalidOperationException>().WithMessage("*completed*");

            middlewareProbe.Calls.Should().Be(0);
            (await Fixture.CountTimeJobsAsync(ct)).Should().Be(0);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }
}
