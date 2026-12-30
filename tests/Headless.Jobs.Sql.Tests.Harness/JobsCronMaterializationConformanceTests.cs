// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using Headless.Jobs;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

public abstract class JobsCronMaterializationConformanceTests<TFixture>(TFixture fixture) : TestBase
    where TFixture : class, IJobsCoordinationFixture
{
    private static readonly DateTimeOffset _BaseTime = new(2035, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public virtual async Task bulk_reads_definitions_once_after_ordered_locks()
    {
        var log = new CommandLog();
        var definitions = _Definitions();
        await using var host = await _SetupAsync(log, definitions: definitions);
        var candidates = definitions
            .AsEnumerable()
            .Reverse()
            .SelectMany(definition => new[] { _Occurrence(definition.Id), _Occurrence(definition.Id, 1) })
            .ToArray();
        log.Armed = true;

        (await host.Persistence.InsertCronJobOccurrencesAsync(candidates, AbortToken)).Should().Be(6);

        log.Armed = false;
        Logger.LogInformation(
            "Definition phase: {Locks} locking updates + {Reads} definition reads",
            log.LockIds.Count,
            log.Reads
        );
        log.LockIds.Should().Equal(definitions.Select(x => x.Id).Order());
        log.Reads.Should().Be(1);
        log.Phases.Should().Equal("lock", "lock", "lock", "read");

        var stored = await _LoadOccurrencesAsync(host);
        stored.Should().HaveCount(6);
        foreach (var candidate in candidates.Concat(stored))
        {
            var definition = definitions.Single(x => x.Id == candidate.CronJobId);
            candidate.Function.Should().Be(definition.Function);
            candidate.ContractVersion.Should().Be(definition.ContractVersion);
            candidate.Request.Should().Equal(definition.Request!);
            candidate.CorrelationId.Should().Be(definition.CorrelationId);
            candidate.CausationId.Should().Be(definition.CausationId);
        }

        candidates.Should().OnlyContain(row => row.CronJob == null);
    }

    public virtual async Task empty_batch_issues_no_definition_commands()
    {
        var log = new CommandLog();
        await using var host = await _SetupAsync(log);
        log.Armed = true;
        (await host.Persistence.InsertCronJobOccurrencesAsync([], AbortToken)).Should().Be(0);
        log.Phases.Should().BeEmpty();
    }

    public virtual async Task missing_definition_rolls_back_and_leaves_inputs_unchanged()
    {
        // No command log: nothing here reads one, so a provider without command events runs this case too.
        var definition = _Definitions()[0];
        await using var host = await _SetupAsync(interceptor: null, definitions: [definition]);
        var candidates = new[]
        {
            _Occurrence(definition.Id),
            _Occurrence(Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff")),
        };
        var insert = () => host.Persistence.InsertCronJobOccurrencesAsync(candidates, AbortToken);

        await insert
            .Should()
            .ThrowExactlyAsync<InvalidOperationException>()
            .WithMessage("A cron occurrence requires an existing definition.");

        candidates.Should().OnlyContain(row => row.Function == "stale-caller");
        (await _LoadOccurrencesAsync(host)).Should().BeEmpty();
        // A subsequent write to the fenced definition must succeed after the failed transaction rolls back.
        (await host.Persistence.InsertCronJobOccurrencesAsync([candidates[0]], AbortToken)).Should().Be(1);
    }

    public virtual async Task retry_rebuilds_context_candidates_and_definition_snapshots()
    {
        var log = new CommandLog();
        var definitions = _Definitions();
        var inserts = 0;
        // Fails the second occurrence insert, after the first one has written its row and snapshot.
        var fault = new JobsCommandFault(
            command =>
                SqlStatementKind.Is(command.CommandText, "INSERT")
                && command.CommandText.Contains(fixture.JobsTable("CronJobOccurrences"), StringComparison.Ordinal)
                && ++inserts == 2,
            static () => new JobsInjectedFault()
        );
        await using var host = await _SetupAsync(new JobsCommandInterceptors(log, fault), definitions: definitions);
        var candidates = definitions.Select(definition => _Occurrence(definition.Id)).ToArray();
        fault.Arm();
        log.Armed = true;

        (await host.Persistence.InsertCronJobOccurrencesAsync(candidates, AbortToken)).Should().Be(3);

        log.Armed = false;
        fault.Fired.Should().BeTrue();
        log.LockIds.Should().Equal(definitions.Select(x => x.Id).Order().Concat(definitions.Select(x => x.Id).Order()));
        log.Reads.Should().Be(2);

        var stored = await _LoadOccurrencesAsync(host);
        stored.Should().HaveCount(3);
        foreach (var row in stored.Concat(candidates))
        {
            row.Request.Should().Equal(definitions.Single(x => x.Id == row.CronJobId).Request!);
            row.ScheduledAt.Should().Be(_BaseTime);
        }
    }

    public virtual async Task definition_edit_waits_until_the_complete_snapshot_batch_commits()
    {
        var log = new CommandLog { PauseRead = true };
        var definitions = _Definitions();
        await using var host = await _SetupAsync(log, definitions: definitions);
        var candidates = definitions.Select(definition => _Occurrence(definition.Id)).ToArray();
        log.Armed = true;
        // The hook holds the calling thread, so the insert starts on another one.
        var insert = Task.Run(() => host.Persistence.InsertCronJobOccurrencesAsync(candidates, AbortToken), AbortToken);
        await log.ReadReached.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken);
        await using var editor = await _OpenTablesAsync(host);
        var edit = editor
            .Set<CronJobEntity>()
            .Where(x => x.Id == definitions[0].Id)
            .ExecuteUpdateAsync(
                setters =>
                    setters.SetProperty(x => x.Function, "edited-after-snapshot").SetProperty(x => x.Request, [99]),
                AbortToken
            );
        try
        {
            // real-wait: a negative check; a statement blocked on the snapshot's lock raises no signal
            _ = await Task.WhenAny(edit, Task.Delay(TimeSpan.FromMilliseconds(200), AbortToken));
            edit.IsCompleted.Should().BeFalse();
        }
        finally
        {
            log.ResumeRead.TrySetResult();
            await insert;
            await edit;
        }

        log.Armed = false;
        foreach (var occurrence in await _LoadOccurrencesAsync(host))
        {
            var definition = definitions.Single(x => x.Id == occurrence.CronJobId);
            occurrence.Function.Should().Be(definition.Function);
            occurrence.Request.Should().Equal(definition.Request!);
        }

        await using var context = await _OpenTablesAsync(host);
        (await context.Set<CronJobEntity>().SingleAsync(x => x.Id == definitions[0].Id, AbortToken))
            .Function.Should()
            .Be("edited-after-snapshot");
    }

    private async Task<StartedJobsHost> _SetupAsync(
        JobsCommandInterceptor? interceptor,
        CronJobEntity[]? definitions = null
    )
    {
        var host = await fixture.StartHostAsync(
            "materialization",
            interceptor: interceptor,
            start: false,
            cancellationToken: AbortToken
        );

        if (definitions is { Length: > 0 })
        {
            await using var context = await _OpenTablesAsync(host);
            context.Set<CronJobEntity>().AddRange(definitions);
            await context.SaveChangesAsync(AbortToken);
        }

        return host;
    }

    private static Task<JobsTestDb> _OpenTablesAsync(StartedJobsHost host)
    {
        return host.Services.GetRequiredService<JobsTestDbFactory>().CreateDbContextAsync(AbortToken);
    }

    private static async Task<CronJobOccurrenceEntity[]> _LoadOccurrencesAsync(StartedJobsHost host)
    {
        await using var context = await _OpenTablesAsync(host);
        return await context.Set<CronJobOccurrenceEntity>().ToArrayAsync(AbortToken);
    }

    private static CronJobEntity[] _Definitions() =>
        [
            .. Enumerable
                .Range(1, 3)
                .Select(i => new CronJobEntity
                {
                    // The trailing bytes reverse SQL Server's native uniqueidentifier order relative to .NET Guid order.
                    Id = Guid.Parse(
                        string.Create(CultureInfo.InvariantCulture, $"0000000{i}-0000-0000-0000-00000000000{4 - i}")
                    ),
                    Function = string.Create(CultureInfo.InvariantCulture, $"materialization-{i}"),
                    ContractVersion = "1",
                    Expression = "0 * * * * *",
                    Request = [(byte)i],
                    CorrelationId = string.Create(CultureInfo.InvariantCulture, $"correlation-{i}"),
                    CausationId = string.Create(CultureInfo.InvariantCulture, $"cause-{i}"),
                }),
        ];

    private static CronJobOccurrenceEntity _Occurrence(Guid definitionId, int minute = 0) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = definitionId,
            Function = "stale-caller",
            Request = [88],
            ScheduledAt = _BaseTime.AddMinutes(minute),
        };

    private sealed class CommandLog : JobsCommandInterceptor
    {
        public bool Armed { get; set; }
        public bool PauseRead { get; set; }
        public int Reads { get; private set; }
        public List<Guid> LockIds { get; } = [];
        public List<string> Phases { get; } = [];
        public TaskCompletionSource ReadReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ResumeRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void CommandExecuting(DbCommand command)
        {
            if (!Armed)
            {
                return;
            }

            if (_Matches(command, "UPDATE", "ScheduleRevision", "schedule_revision"))
            {
                LockIds.Add(command.Parameters.Cast<DbParameter>().Select(x => x.Value).OfType<Guid>().Single());
                Phases.Add("lock");
            }
            else if (_Matches(command, "SELECT", "CronJobs", "cron_jobs"))
            {
                Reads++;
                Phases.Add("read");

                if (PauseRead)
                {
                    PauseRead = false;
                    ReadReached.TrySetResult();
                    Hold(() => ResumeRead.Task.WaitAsync(TimeSpan.FromSeconds(10), AbortToken));
                }
            }
        }

        private static bool _Matches(DbCommand command, string verb, string pascal, string snake) =>
            SqlStatementKind.Is(command.CommandText, verb)
            && (
                command.CommandText.Contains(pascal, StringComparison.Ordinal)
                || command.CommandText.Contains(snake, StringComparison.Ordinal)
            );
    }
}
