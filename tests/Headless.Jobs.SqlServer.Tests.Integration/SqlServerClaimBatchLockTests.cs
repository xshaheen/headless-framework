// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.Jobs;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.Data.SqlClient;

namespace Tests;

[Collection<SqlServerJobsClaimsCollection>]
public sealed class SqlServerClaimBatchLockTests(SqlServerJobsCoordinationFixture fixture) : TestBase
{
    [Fact]
    public async Task direct_claim_leaves_candidates_past_its_batch_unlocked_for_concurrent_claimers()
    {
        var ct = AbortToken;
        await using var hostA = await fixture.StartHostAsync("claim-chunk-a", ct);
        await using var hostB = await fixture.StartPeerHostAsync("claim-chunk-b", ct);

        // 120 due trees (20 past the 100-root MaxClaimBatchSize). Root 0 is made earlier than roots 1..119 so hostA's
        // first 100-root chunk always includes it; holding an X lock on root 0's child pauses hostA inside
        // _StampDescendantsAsync while its transaction still holds every lock from _ClaimRootsAsync.
        var children = new TimeJobEntity[120];
        var roots = new TimeJobEntity[120];
        var firstRootTime = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var otherRootsTime = firstRootTime.AddMilliseconds(100);
        for (var i = 0; i < roots.Length; i++)
        {
            children[i] = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "chunk-child",
                RunCondition = RunCondition.OnSuccess,
            };
            roots[i] = new TimeJobEntity
            {
                Id = Guid.NewGuid(),
                Function = "chunk-root",
                ScheduledAt = i == 0 ? firstRootTime : otherRootsTime,
                Children = [children[i]],
            };
        }

        await hostA.Persistence.AddTimeJobsAsync(roots, ct);

        var candidates = (await hostA.Persistence.GetEarliestTimeJobsAsync(ct)).Jobs;
        candidates.Should().HaveCount(roots.Length);

        await fixture.ExecuteSqlAsync(
            $"UPDATE {fixture.QualifiedTimeJobsTable} SET [ScheduledAt] = CASE WHEN [Id] = @firstId THEN {fixture.UtcNowOffsetSqlExpression(-60)} ELSE {fixture.UtcNowOffsetSqlExpression(-10)} END WHERE [ScheduledAt] IS NOT NULL;",
            ct,
            ("@firstId", roots[0].Id)
        );

        await using var holder = (SqlConnection)fixture.CreateConnection();
        await holder.OpenAsync(ct);
        await using var tx = (SqlTransaction)
            await holder.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted, ct);
        int holderSpid;
        await using (var spidCmd = new SqlCommand("SELECT CAST(@@SPID AS int);", holder, tx))
        {
            holderSpid = (int)(await spidCmd.ExecuteScalarAsync(ct))!;
        }

#pragma warning disable CA2100 // Fixture-qualified table name with parameterized id.
        await using (
            var lockFirstChild = new SqlCommand(
                $"UPDATE {fixture.QualifiedTimeJobsTable} SET [LeaseHolder] = 'pause@1' WHERE [Id] = @id;",
                holder,
                tx
            )
        )
#pragma warning restore CA2100
        {
            lockFirstChild.Parameters.AddWithValue("@id", children[0].Id);
            (await lockFirstChild.ExecuteNonQueryAsync(ct)).Should().Be(1);
        }

        Task<TimeJobEntity[]>? hostAClaimTask = null;
        TimeJobEntity[] hostBClaimed;
        try
        {
            hostAClaimTask = hostA.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct).AsTask();

            // Wait deterministically until hostA has finished _ClaimRootsAsync and paused on children[0] inside
            // _StampDescendantsAsync while still holding its open transaction.
            await Eventually.UntilAsync(
                async probeCt =>
                {
                    await using var monitor = (SqlConnection)fixture.CreateConnection();
                    await monitor.OpenAsync(probeCt);
                    await using var check = new SqlCommand(
                        "SELECT COUNT(*) FROM sys.dm_os_waiting_tasks WHERE blocking_session_id = @spid AND wait_type LIKE 'LCK_M_%';",
                        monitor
                    );
                    check.Parameters.AddWithValue("@spid", holderSpid);
                    return Convert.ToInt32(await check.ExecuteScalarAsync(probeCt), CultureInfo.InvariantCulture) > 0;
                },
                blocked => blocked,
                timeout: TimeSpan.FromSeconds(15),
                interval: TimeSpan.FromMilliseconds(25),
                cancellationToken: ct
            );

            // While hostA holds its 100-root claim transaction open, hostB must claim the 20 remaining roots
            // immediately instead of skipping them due to leftover UPDLOCKs past hostA's batch.
            hostBClaimed = await hostB.Persistence.QueueTimeJobsAsync(candidates, ct).ToArrayAsync(ct);
        }
        finally
        {
            await tx.RollbackAsync(ct);
            if (hostAClaimTask is not null)
            {
                await hostAClaimTask;
            }
        }

        var hostAClaimed = await hostAClaimTask;
        hostAClaimed.Should().HaveCount(100);
        hostBClaimed
            .Should()
            .HaveCount(
                20,
                "a concurrent claimer must claim the candidates past hostA's 100-root batch while hostA's transaction is open"
            );
        hostAClaimed
            .Select(x => x.Id)
            .Concat(hostBClaimed.Select(x => x.Id))
            .Should()
            .BeEquivalentTo(roots.Select(x => x.Id));
    }
}
