// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Tests;

/// <summary>
/// Provider conformance for the feature-owned storage schema: configuring <c>JobsStorageOptions.Schema</c> must move
/// EVERY Jobs table, the non-generic idempotency reservation table included, and must leave nothing behind in the
/// default schema. The reservation table is the interesting half — it was mapped to a constant schema, so an
/// override used to split the store across two schemas with no error anywhere.
/// </summary>
public abstract class JobsCustomSchemaConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private const string _Schema = JobsCoordinationFixtureExtensions.CustomSchemaName;
    private const string _DefaultSchema = HeadlessStorageDefaults.Schema;
    private const string _TimeJobsTable = "TimeJobs";
    private const string _ReservationsTable = "TimeJobIdempotencyReservations";
    private const string _WorkflowInstancesTable = "WorkflowInstances";
    private const string _JobValuesTable = "JobValues";
    private const string _JobSignalKeysTable = "JobSignalKeys";
    private const string _JobSignalQuotaBucketsTable = "JobSignalQuotaBuckets";
    private const string _JobCompensationDescriptorsTable = "JobCompensationDescriptors";
    private const string _JobWorkflowEventsTable = "JobWorkflowEvents";
    private const string _SchedulePoliciesTable = "SchedulePolicies";

    [Fact]
    public virtual async Task configured_schema_holds_every_jobs_table_including_the_reservation_table()
    {
        var ct = AbortToken;
        await fixture.ResetDatabaseAsync(ct);
        using var host = fixture.BuildCustomSchemaEnqueueHost("custom-schema-a", _Schema);
        await JobsCoordinationFixtureExtensions.CreateJobsSchemaAsync(host, ct);
        await host.StartAsync(ct);

        try
        {
            var scheduler = host.Services.GetRequiredService<IJobScheduler>();

            // A plain enqueue exercises the time-job mapping; the idempotent one additionally forces a write through
            // the reservation table, so a reservation stranded in the default schema fails here rather than silently.
            await scheduler.EnqueueAsync(new CoordinatedFacadeRequest(Guid.NewGuid(), "plain"), ct);
            if (fixture.SupportsKeyedAndIdempotency)
            {
                await scheduler.EnqueueAsync(
                    new CoordinatedFacadeRequest(Guid.NewGuid(), "idempotent"),
                    new JobOptions { IdempotencyKey = "custom-schema-key", IdempotencyTtl = TimeSpan.FromMinutes(10) },
                    ct
                );
            }

            (await fixture.TableExistsAsync(_Schema, _TimeJobsTable, ct))
                .Should()
                .BeTrue("the configured schema owns the time-job table");
            (await fixture.TableExistsAsync(_Schema, _ReservationsTable, ct))
                .Should()
                .BeTrue("the reservation table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _WorkflowInstancesTable, ct))
                .Should()
                .BeTrue("the workflow instances table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _JobValuesTable, ct))
                .Should()
                .BeTrue("the job values table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _JobSignalKeysTable, ct))
                .Should()
                .BeTrue("the signal keys table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _JobSignalQuotaBucketsTable, ct))
                .Should()
                .BeTrue("the signal quota buckets table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _JobCompensationDescriptorsTable, ct))
                .Should()
                .BeTrue("the compensation descriptors table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _JobWorkflowEventsTable, ct))
                .Should()
                .BeTrue("the workflow events table follows the same option as every other Jobs table");
            (await fixture.TableExistsAsync(_Schema, _SchedulePoliciesTable, ct))
                .Should()
                .BeTrue("the schedule policies table follows the same option as every other Jobs table");

            (await fixture.TableExistsAsync(_DefaultSchema, _TimeJobsTable, ct))
                .Should()
                .BeFalse("nothing may be left behind in the default schema once an override is configured");
            (await fixture.TableExistsAsync(_DefaultSchema, _ReservationsTable, ct))
                .Should()
                .BeFalse("a reservation table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _WorkflowInstancesTable, ct))
                .Should()
                .BeFalse("a workflow instances table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _JobValuesTable, ct))
                .Should()
                .BeFalse("a job values table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _JobSignalKeysTable, ct))
                .Should()
                .BeFalse("a signal keys table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _JobSignalQuotaBucketsTable, ct))
                .Should()
                .BeFalse("a signal quota buckets table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _JobCompensationDescriptorsTable, ct))
                .Should()
                .BeFalse(
                    "a compensation descriptors table in the default schema is the exact split this option prevents"
                );
            (await fixture.TableExistsAsync(_DefaultSchema, _JobWorkflowEventsTable, ct))
                .Should()
                .BeFalse("a workflow events table in the default schema is the exact split this option prevents");
            (await fixture.TableExistsAsync(_DefaultSchema, _SchedulePoliciesTable, ct))
                .Should()
                .BeFalse("a schedule policies table in the default schema is the exact split this option prevents");

            // Existence alone would also pass if the runtime wrote nowhere, so assert the rows landed in the moved
            // tables: one job per enqueue, and one reservation where the store takes an idempotency key.
            var reservations = fixture.SupportsKeyedAndIdempotency ? 1 : 0;
            (await fixture.CountRowsAsync(_Schema, _TimeJobsTable, ct)).Should().Be(1 + reservations);
            (await fixture.CountRowsAsync(_Schema, _ReservationsTable, ct)).Should().Be(reservations);
        }
        finally
        {
            await host.StopAsync(ct);
        }
    }
}
