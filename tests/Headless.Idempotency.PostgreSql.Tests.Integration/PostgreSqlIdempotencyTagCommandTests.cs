// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Diagnostics;
using Headless.Idempotency;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

[Collection<PostgreSqlIdempotencyFixture>]
public sealed class PostgreSqlIdempotencyTagCommandTests(PostgreSqlIdempotencyFixture fixture) : TestBase
{
    private static readonly ActivitySource _CountingSource = new("Tests.IdempotencyTagCommands");

    [Fact]
    public async Task should_add_several_tags_in_a_single_insert_command()
    {
        // given
        await using var host = await fixture.CreateHostAsync(cancellationToken: AbortToken);
        var admitted = await host.Operations.AdmitAsync(
            $"hot-tags-{Guid.NewGuid():N}",
            IdempotencyFingerprint.Compute("hot-tags-request"),
            leaseDuration: TimeSpan.FromMinutes(5),
            retention: TimeSpan.FromHours(1),
            cancellationToken: AbortToken
        );
        IReadOnlyList<string> inserts = null!;

        await fixture.RunUnitAsync(
            host,
            async unit =>
            {
                // when
                inserts = await _CaptureTagInsertsAsync(() =>
                    unit.Idempotency.AddTagsAsync(admitted, ["order:1", "customer:2", "item:3"], AbortToken)
                );
            },
            AbortToken
        );

        // then
        inserts.Should().ContainSingle("one command inserts every tag of the call");
    }

    /// <summary>
    /// Captures the tag inserts Npgsql runs under one root activity, so commands other tests run in parallel are not
    /// counted: each command's activity joins the ambient trace the call flows in.
    /// </summary>
    private static async Task<IReadOnlyList<string>> _CaptureTagInsertsAsync(Func<ValueTask> action)
    {
        var inserts = new ConcurrentQueue<string>();
        ActivityTraceId? trace = null;
        using var listener = new ActivityListener
        {
            // By name: comparing to the source itself would create it inside this callback, too late to be listened to.
            ShouldListenTo = static source => source.Name is "Npgsql" or "Tests.IdempotencyTagCommands",
            Sample = static (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                var sql = (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) as string;

                if (
                    activity.TraceId == trace
                    && sql?.Contains("INSERT INTO", StringComparison.Ordinal) == true
                    && sql.Contains("idempotency_record_tags", StringComparison.Ordinal)
                )
                {
                    inserts.Enqueue(sql);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        using (var root = _CountingSource.StartActivity("count"))
        {
            root.Should().NotBeNull();
            trace = root!.TraceId;
            await action();
        }

        return [.. inserts];
    }
}
