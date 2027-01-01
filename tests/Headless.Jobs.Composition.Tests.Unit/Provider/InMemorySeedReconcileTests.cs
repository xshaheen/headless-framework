// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Headless.Hosting;
using Headless.Jobs;
using Headless.Jobs.BackgroundServices;
using Headless.Jobs.Provider;
using Headless.Primitives;
using Headless.Reliability;
using Headless.Testing.Tests;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Tests.Provider;

/// <summary>
/// The in-memory store reconciles one owner's seeded cron definitions the way the relational store does: matched by
/// id, deleting what the owner no longer declares, and never touching runtime rows or another owner's rows. The
/// host-level cases drive the real seeder over the recurring jobs an app declares on its Jobs options, and the startup
/// validation that rejects a declaration before any seed writes.
/// </summary>
public sealed class InMemorySeedReconcileTests : TestBase
{
    private const string _Owner = "billing-app";
    private const string _OtherOwner = "reports-app";
    private const string _Function = "seed.cleanup";
    private const string _SeededExpression = "0 */5 * * * *";
    private const string _RuntimeExpression = "0 0 * * * *";
    private static readonly DateTimeOffset _Now = new(2026, 7, 26, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task should_retire_a_removed_declaration_with_a_running_occurrence_and_delete_pending_occurrences()
    {
        var provider = _Create();
        var declared = _Declaration("daily-us", [], _CanonicalHash(""));
        await provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);
        CronJobOccurrenceEntity[] occurrences =
        [
            _Occurrence(declared.Id, JobStatus.Idle, 0),
            _Occurrence(declared.Id, JobStatus.Queued, 1),
            _Occurrence(declared.Id, JobStatus.InProgress, 2),
            _Occurrence(declared.Id, JobStatus.Succeeded, 3),
        ];
        await provider.InsertCronJobOccurrencesAsync(occurrences, AbortToken);
        await _EditAsync(provider, declared.Id, x => x.UpdatedAt = _Now.AddMinutes(-1));

        await provider.MigrateDefinedCronJobsAsync(_Owner, [], AbortToken);
        await provider.MigrateDefinedCronJobsAsync(_Owner, [], AbortToken);

        var retired = (await provider.GetCronJobByIdAsync(declared.Id, AbortToken))!;
        retired.IsPaused.Should().BeTrue();
        retired.InitIdentifier.Should().Be($"headless.jobs.seed:{_Owner}:retired:decl:daily-us");
        retired.UpdatedAt.Should().Be(_Now);
        var kept = await provider.GetAllCronJobOccurrencesAsync(x => x.CronJobId == declared.Id, AbortToken);
        kept.Select(x => x.Id).Should().BeEquivalentTo(occurrences.Skip(2).Select(x => x.Id));
        kept.Select(x => x.Status).Should().BeEquivalentTo([JobStatus.InProgress, JobStatus.Succeeded]);
    }

    [Fact]
    public async Task should_delete_a_retired_declaration_on_the_next_seed_after_its_running_occurrence_completes()
    {
        var provider = _Create();
        var declared = _Declaration("daily-us", [], _CanonicalHash(""));
        await provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);
        var running = _Occurrence(declared.Id, JobStatus.InProgress);
        await provider.InsertCronJobOccurrencesAsync([running], AbortToken);
        await provider.MigrateDefinedCronJobsAsync(_Owner, [], AbortToken);
        var completed = new JobExecutionState
        {
            JobId = running.Id,
            FunctionName = declared.Function,
            ClaimOwner = "node-a@incarnation",
            ClaimGeneration = 1,
        }.SetProperty(x => x.Status, JobStatus.Succeeded);
        (await provider.UpdateCronJobOccurrenceAsync(completed, AbortToken))
            .Should()
            .Be(1, "retirement must keep the occurrence writable by its running worker");

        await provider.MigrateDefinedCronJobsAsync(_Owner, [], AbortToken);

        (await provider.GetCronJobByIdAsync(declared.Id, AbortToken)).Should().BeNull();
        (await provider.GetAllCronJobOccurrencesAsync(x => x.CronJobId == declared.Id, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_restore_and_unpause_a_redeclared_retired_row_even_when_its_schedule_has_not_changed()
    {
        var provider = _Create();
        var declared = _Declaration("daily-us", [], _CanonicalHash(""));
        await provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);
        await provider.InsertCronJobOccurrencesAsync([_Occurrence(declared.Id, JobStatus.InProgress)], AbortToken);
        await provider.MigrateDefinedCronJobsAsync(_Owner, [], AbortToken);
        var retired = (await provider.GetCronJobByIdAsync(declared.Id, AbortToken))!;
        retired.InitIdentifier.Should().Be($"headless.jobs.seed:{_Owner}:retired:decl:daily-us");
        retired.IsPaused.Should().BeTrue();
        var revisionBefore = retired.ScheduleRevision;

        await provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);

        var restored = (await provider.GetCronJobByIdAsync(declared.Id, AbortToken))!;
        restored.InitIdentifier.Should().Be(declared.Marker);
        restored.IsPaused.Should().BeFalse();
        restored.Expression.Should().Be(declared.Expression);
        restored.ScheduleRevision.Should().Be(revisionBefore + 1);
        restored.ReconciledThrough.Should().Be(default);
        restored.NextDueAt.Should().Be(default);
    }

    [Fact]
    public async Task should_delete_a_seeded_row_and_its_occurrences_when_the_next_seed_no_longer_declares_it()
    {
        var provider = _Create();
        await _SeedAsync(provider, _Owner, [_Function, "seed.kept"]);
        var removed = (await provider.GetCronJobsAsync(x => x.Function == _Function, AbortToken)).Single();
        await provider.InsertCronJobOccurrencesAsync([_Occurrence(removed.Id, JobStatus.Idle, 5)], AbortToken);

        await _SeedAsync(provider, _Owner, ["seed.kept"]);

        (await provider.GetCronJobsAsync(predicate: null, AbortToken))
            .Select(x => x.Function)
            .Should()
            .Equal("seed.kept");
        (await provider.GetAllCronJobOccurrencesAsync(x => x.CronJobId == removed.Id, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_keep_another_owners_seeded_row_when_this_owner_removes_the_same_function()
    {
        var provider = _Create();
        await _SeedAsync(provider, _OtherOwner, [_Function]);
        await _SeedAsync(provider, _Owner, [_Function]);

        await _SeedAsync(provider, _Owner, []);

        (await provider.GetCronJobsAsync(predicate: null, AbortToken))
            .Should()
            .ContainSingle()
            .Which.Function.Should()
            .Be(_Function);
    }

    [Fact]
    public async Task should_leave_a_runtime_row_of_an_attributed_function_unchanged()
    {
        var provider = _Create();
        var runtime = _RuntimeRow();
        await provider.InsertCronJobsAsync([runtime], AbortToken);

        await _SeedAsync(provider, _Owner, [_Function]);
        await _SeedAsync(provider, _Owner, []);
        await _SeedAsync(provider, _Owner, [_Function]);

        var rows = await provider.GetCronJobsAsync(predicate: null, AbortToken);
        var stored = rows.Should().ContainSingle(x => x.Id == runtime.Id).Subject;
        stored.Expression.Should().Be(_RuntimeExpression);
        stored.InitIdentifier.Should().BeNull();
        rows.Should().ContainSingle(x => x.Id != runtime.Id).Which.Expression.Should().Be(_SeededExpression);
    }

    [Fact]
    public async Task should_refuse_a_row_at_a_declared_id_without_the_seed_marker_and_write_nothing()
    {
        var provider = _Create();
        var declaredId = _CronSeed(_Owner, _Function).Id;
        await provider.InsertCronJobsAsync([_RuntimeRow(declaredId)], AbortToken);
        await _SeedAsync(provider, _Owner, ["seed.removed"]);

        var act = () => _SeedAsync(provider, _Owner, [_Function]);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*without its marker*");
        var rows = await provider.GetCronJobsAsync(predicate: null, AbortToken);
        rows.Should().ContainSingle(x => x.Id == declaredId).Which.Expression.Should().Be(_RuntimeExpression);
        rows.Should().ContainSingle(x => x.Function == "seed.removed", "the refused seed deletes nothing either");
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Declared recurring jobs, seeded through the host's seeder
    // ----------------------------------------------------------------------------------------------------------------

    private const string _ReportFunction = "seed.report";
    private const string _NightlyFunction = "seed.nightly";
    private const string _NightlyAttributeCron = "0 0 3 * * *";
    private const string _DailyCron = "0 0 6 * * *";

    // Reads a stored payload independently of the request serializer that wrote it; web defaults accept either casing.
    private static readonly JsonSerializerOptions _ReadJson = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task should_seed_one_row_per_declaration_of_one_job_with_its_own_zone_and_arguments()
    {
        await using var host = _CreateHost(options =>
            options
                .SeedRecurringJob(
                    "daily-eu",
                    new ReportArgs("eu"),
                    _DailyCron,
                    new RecurringJobOptions
                    {
                        TimeZoneId = "Europe/Berlin",
                        Description = "EU report",
                        Retries = 4,
                        RetryDelays =
                        [
                            TimeSpan.FromSeconds(10),
                            TimeSpan.FromSeconds(20),
                            TimeSpan.FromSeconds(30),
                            TimeSpan.FromSeconds(40),
                        ],
                        OnNodeDeath = NodeDeathPolicy.MarkFailed,
                        CorrelationId = "corr-eu",
                        CausationId = "cause-eu",
                    }
                )
                .SeedRecurringJob(
                    "daily-us",
                    new ReportArgs("us"),
                    _DailyCron,
                    new RecurringJobOptions { TimeZoneId = "America/New_York" }
                )
        );

        await _RunSeedAsync(host);
        await _RunSeedAsync(host);

        var rows = await _Store(host).GetCronJobsAsync(x => x.Function == _ReportFunction, AbortToken);
        rows.Should().HaveCount(2, "each declaration is its own definition, and a second seed adds none");
        var eu = rows.Should().ContainSingle(x => x.TimeZoneId == "Europe/Berlin").Subject;
        eu.InitIdentifier.Should().Be($"headless.jobs.seed:{_Owner}:decl:daily-eu");
        eu.Expression.Should().Be(_DailyCron);
        _Region(eu).Should().Be("eu");
        eu.ContractVersion.Should().Be("3", "the row is labelled with the registered contract version");
        eu.Description.Should().Be("EU report");
        eu.Retries.Should().Be(4);
        eu.RetryDelays.Should()
            .Equal(
                TimeSpan.FromSeconds(10),
                TimeSpan.FromSeconds(20),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(40)
            );
        eu.OnNodeDeath.Should().Be(NodeDeathPolicy.MarkFailed);
        eu.CorrelationId.Should().Be("corr-eu");
        eu.CausationId.Should().Be("cause-eu");
        var us = rows.Should().ContainSingle(x => x.TimeZoneId == "America/New_York").Subject;
        us.InitIdentifier.Should().Be($"headless.jobs.seed:{_Owner}:decl:daily-us");
        _Region(us).Should().Be("us");
        us.OnNodeDeath.Should().Be(NodeDeathPolicy.Retry);
    }

    [Fact]
    public async Task should_delete_a_removed_declaration_and_its_occurrences_but_keep_runtime_and_foreign_rows()
    {
        await using var first = _CreateHost(options =>
            options
                .SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron)
                .SeedRecurringJob("daily-us", new ReportArgs("us"), _DailyCron)
        );
        var store = _Store(first);
        await _RunSeedAsync(first);
        var runtimeId = await first
            .GetRequiredService<IJobScheduler>()
            .ScheduleRecurringAsync(new ReportArgs("runtime"), _DailyCron, AbortToken);
        await using var otherApp = _CreateHost(
            options => options.SeedOwner(_OtherOwner).SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron),
            store
        );
        await _RunSeedAsync(otherApp);
        var removed = (
            await store.GetCronJobsAsync(
                x => x.InitIdentifier == $"headless.jobs.seed:{_Owner}:decl:daily-eu",
                AbortToken
            )
        ).Single();
        await store.InsertCronJobOccurrencesAsync([_Occurrence(removed.Id, JobStatus.Idle, 5)], AbortToken);
        await using var second = _CreateHost(
            options => options.SeedRecurringJob("daily-us", new ReportArgs("us"), _DailyCron),
            store
        );

        await _RunSeedAsync(second);

        var rows = await store.GetCronJobsAsync(x => x.Function == _ReportFunction, AbortToken);
        rows.Select(x => x.InitIdentifier)
            .Should()
            .BeEquivalentTo(
                [null, $"headless.jobs.seed:{_OtherOwner}:decl:daily-eu", $"headless.jobs.seed:{_Owner}:decl:daily-us"],
                "only this owner's removed declaration goes"
            );
        _Region(rows.Single(x => x.Id == runtimeId)).Should().Be("runtime");
        (await store.GetAllCronJobOccurrencesAsync(x => x.CronJobId == removed.Id, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_resolve_a_percent_cron_of_a_declaration_from_configuration()
    {
        await using var host = _CreateHost(
            options => options.SeedRecurringJob("daily-eu", new ReportArgs("eu"), "%Jobs:Report:Cron%"),
            configuration: new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["Jobs:Report:Cron"] = "0 15 6 * * *",
            }
        );

        await _RunSeedAsync(host);

        var row = (await _Store(host).GetCronJobsAsync(x => x.Function == _ReportFunction, AbortToken)).Single();
        row.Expression.Should().Be("0 15 6 * * *");
    }

    [Fact]
    public async Task should_replace_the_row_when_a_declaration_key_is_renamed()
    {
        await using var first = _CreateHost(options =>
            options.SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron)
        );
        var store = _Store(first);
        await _RunSeedAsync(first);
        await using var second = _CreateHost(
            options => options.SeedRecurringJob("daily-europe", new ReportArgs("eu"), _DailyCron),
            store
        );

        await _RunSeedAsync(second);

        var rows = await store.GetCronJobsAsync(x => x.Function == _ReportFunction, AbortToken);
        rows.Should()
            .ContainSingle()
            .Which.InitIdentifier.Should()
            .Be($"headless.jobs.seed:{_Owner}:decl:daily-europe");
    }

    [Fact]
    public async Task should_keep_both_rows_when_a_job_has_an_attribute_cron_and_a_declaration()
    {
        await using var host = _CreateHost(options => options.SeedRecurringJob<NightlyJob>("nightly-late", _DailyCron));

        await _RunSeedAsync(host);
        await _RunSeedAsync(host);

        var rows = await _Store(host).GetCronJobsAsync(x => x.Function == _NightlyFunction, AbortToken);
        rows.Select(x => (x.InitIdentifier, x.Expression))
            .Should()
            .BeEquivalentTo([
                ($"headless.jobs.seed:{_Owner}:cron:{_NightlyFunction}", _NightlyAttributeCron),
                ($"headless.jobs.seed:{_Owner}:decl:nightly-late", _DailyCron),
            ]);
    }

    [Fact]
    public async Task should_seed_declarations_and_delete_attribute_rows_when_attribute_seeding_is_ignored()
    {
        await using var first = _CreateHost(options =>
            options.SeedRecurringJob<NightlyJob>("nightly-late", _DailyCron)
        );
        var store = _Store(first);
        await _RunSeedAsync(first);
        await using var second = _CreateHost(
            options => options.IgnoreSeedDefinedCronJobs().SeedRecurringJob<NightlyJob>("nightly-late", _DailyCron),
            store
        );

        await _RunSeedAsync(second);

        var rows = await store.GetCronJobsAsync(predicate: null, AbortToken);
        rows.Should()
            .ContainSingle()
            .Which.InitIdentifier.Should()
            .Be($"headless.jobs.seed:{_Owner}:decl:nightly-late");
    }

    [Fact]
    public async Task should_delete_this_owners_rows_when_nothing_is_declared_any_more()
    {
        await using var first = _CreateHost(options =>
            options.SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron)
        );
        var store = _Store(first);
        await _RunSeedAsync(first);
        var runtimeId = await first
            .GetRequiredService<IJobScheduler>()
            .ScheduleRecurringAsync<NightlyJob>(_DailyCron, AbortToken);
        await using var second = _CreateHost(options => options.IgnoreSeedDefinedCronJobs(), store);

        await _RunSeedAsync(second);

        var rows = await store.GetCronJobsAsync(predicate: null, AbortToken);
        rows.Should().ContainSingle("the runtime row is the only one left").Which.Id.Should().Be(runtimeId);
    }

    [Fact]
    public async Task should_pass_startup_validation_when_every_declaration_has_a_unique_key_and_a_registered_job()
    {
        await using var host = _CreateHost(options =>
            options
                .SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron)
                .SeedRecurringJob<NightlyJob>("nightly-late", _DailyCron)
        );

        var act = async () => await _ValidateStartupAsync(host);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_fail_startup_validation_and_write_nothing_when_two_declarations_share_a_key()
    {
        await using var host = _CreateHost(options =>
            options
                .SeedRecurringJob("daily", new ReportArgs("eu"), _DailyCron)
                .SeedRecurringJob<NightlyJob>("daily", _DailyCron)
        );

        var validate = async () => await _ValidateStartupAsync(host);
        var seed = async () => await _RunSeedAsync(host);

        await validate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'daily'*more than once*");
        await seed.Should().ThrowAsync<ArgumentException>();
        (await _Store(host).GetCronJobsAsync(predicate: null, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_fail_startup_validation_and_write_nothing_when_a_declared_argument_type_has_no_job()
    {
        await using var host = _CreateHost(options =>
            options.SeedRecurringJob("orphan", new UnregisteredArgs(1), _DailyCron)
        );

        var validate = async () => await _ValidateStartupAsync(host);
        var seed = async () => await _RunSeedAsync(host);

        await validate.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'orphan'*");
        await seed.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'orphan'*");
        (await _Store(host).GetCronJobsAsync(predicate: null, AbortToken))
            .Should()
            .BeEmpty("the attribute cron is not written either when one declaration cannot be built");
    }

    [Theory]
    [InlineData("0 0 * * *", null, null, false, "*'daily-eu'*invalid*")]
    [InlineData("not a cron", null, null, false, "*'daily-eu'*invalid*")]
    [InlineData("%Jobs:Missing:Cron%", null, null, false, "*'daily-eu'*Jobs:Missing:Cron*")]
    [InlineData(_DailyCron, -1, null, false, "*'daily-eu' has invalid options*")]
    [InlineData(_DailyCron, null, "Nowhere/Atlantis", false, "*'daily-eu'*Nowhere/Atlantis*")]
    [InlineData(_DailyCron, null, null, true, "*'orphan'*")]
    public async Task should_fail_startup_validation_when_a_declaration_is_invalid(
        string cron,
        int? retries,
        string? timeZoneId,
        bool unregisteredJob,
        string expectedMessage
    )
    {
        await using var host = _CreateHost(options =>
        {
            if (unregisteredJob)
            {
                options.SeedRecurringJob<UnregisteredJob>("orphan", cron);
            }
            else
            {
                options.SeedRecurringJob(
                    "daily-eu",
                    new ReportArgs("eu"),
                    cron,
                    new RecurringJobOptions { Retries = retries, TimeZoneId = timeZoneId }
                );
            }
        });

        var act = async () => await _ValidateStartupAsync(host);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(expectedMessage);
    }

    [Theory]
    [InlineData(0, null, null)]
    [InlineData(null, 99, null)]
    [InlineData(null, null, 99)]
    public async Task should_fail_startup_validation_when_a_declared_creation_policy_is_invalid(
        int? graceSeconds,
        int? onMissedRun,
        int? onOverlap
    )
    {
        var recurring = new RecurringJobOptions
        {
            MissedRunGraceSeconds = graceSeconds,
            OnMissedRun = (MissedRunPolicy?)onMissedRun,
            OnOverlap = (CronOverlapPolicy?)onOverlap,
        };
        await using var host = _CreateHost(options =>
        {
            options.SeedRecurringJob("daily-eu", new ReportArgs("eu"), _DailyCron, recurring);
            options.SeedRecurringWorkflow(
                "nightly-flow",
                JobWorkflow.Start(new ReportArgs("eu")).Build(),
                _DailyCron,
                recurring
            );
        });

        var act = async () => await _ValidateStartupAsync(host);

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("'daily-eu' has invalid options").And.Contain("'nightly-flow' has invalid options");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_a_blank_declaration_key_when_it_is_declared(string key)
    {
        var services = new ServiceCollection();

        var act = () =>
            services.AddHeadlessJobs(options => options.SeedRecurringJob(key, new ReportArgs("eu"), _DailyCron));

        act.Should().Throw<ArgumentException>();
    }

    // ----------------------------------------------------------------------------------------------------------------
    // Code wins on a declaration's expression and arguments; policies and pause stay the operator's
    // ----------------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task should_restore_an_edited_expression_and_keep_the_operators_retries_and_pause()
    {
        await using var host = _CreateHost(options =>
            options.SeedRecurringJob(
                "daily-us",
                new ReportArgs("us"),
                _DailyCron,
                new RecurringJobOptions
                {
                    Retries = 2,
                    RetryDelays = [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20)],
                }
            )
        );
        var store = _Store(host);
        await _RunSeedAsync(host);
        var id = await _DeclarationIdAsync(store, "daily-us");
        await store.PauseCronJobAsync(id, _Now, AbortToken);
        var edited = await _EditAsync(store, id, x =>
        {
            x.Expression = _RuntimeExpression;
            x.Retries = 7;
            x.RetryDelays =
            [
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
            ];
        });

        await _RunSeedAsync(host);

        var reseeded = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        reseeded.Expression.Should().Be(_DailyCron, "code wins on the expression");
        reseeded.ScheduleRevision.Should().Be(edited.ScheduleRevision + 1);
        reseeded.Retries.Should().Be(7, "retries are written only when the definition is created");
        reseeded
            .RetryDelays.Should()
            .Equal(
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5)
            );
        reseeded.IsPaused.Should().BeTrue("the seed never writes pause state");
        _Region(reseeded).Should().Be("us");
    }

    [Theory]
    [InlineData("zone")]
    [InlineData("function")]
    [InlineData("corrupt-payload")]
    public async Task should_restore_drifted_declaration_fields_and_bump_schedule_revision(string drift)
    {
        await using var host = _CreateHost(options =>
            options.SeedRecurringJob(
                "daily-us",
                new ReportArgs("us"),
                _DailyCron,
                new RecurringJobOptions { TimeZoneId = "America/New_York" }
            )
        );
        var store = _Store(host);
        await _RunSeedAsync(host);
        var id = await _DeclarationIdAsync(store, "daily-us");
        var declaredVersion = (await store.GetCronJobByIdAsync(id, AbortToken))!.ContractVersion;
        var edited = await _EditAsync(store, id, x =>
        {
            switch (drift)
            {
                case "zone":
                    x.TimeZoneId = "Europe/Berlin";
                    break;
                case "function":
                    x.Function = _NightlyFunction;
                    break;
                case "corrupt-payload":
                    x.Request = [0x7b, 0xff, 0x00];
                    break;
                default:
                    throw new InvalidOperationException(drift);
            }
        });

        await _RunSeedAsync(host);

        var reseeded = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        reseeded.TimeZoneId.Should().Be("America/New_York");
        reseeded.Expression.Should().Be(_DailyCron);
        reseeded.Function.Should().Be(_ReportFunction);
        reseeded.ContractVersion.Should().Be(declaredVersion);
        _Region(reseeded).Should().Be("us");
        reseeded.ScheduleRevision.Should().Be(edited.ScheduleRevision + 1);
    }

    [Fact]
    public async Task should_restore_an_attribute_cron_job_when_an_operator_repointed_the_row()
    {
        await using var host = _CreateHost(_ => { });
        var store = _Store(host);
        await _RunSeedAsync(host);
        var seeded = (await store.GetCronJobsAsync(x => x.Function == _NightlyFunction, AbortToken)).Single();
        await _EditAsync(store, seeded.Id, x => x.Function = _ReportFunction);

        await _RunSeedAsync(host);

        var reseeded = (await store.GetCronJobByIdAsync(seeded.Id, AbortToken))!;
        reseeded.Function.Should().Be(_NightlyFunction, "the attribute's job owns its seeded row");
        (reseeded.Request ?? []).Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_an_invalid_seed_set_before_the_store_is_called()
    {
        await using var host = _CreateHost(_ => { });
        var manager = host.GetRequiredService<IInternalJobManager>();
        var foreign = _Declaration("daily-eu", [], _CanonicalHash("{}")) with
        {
            Marker = "headless.jobs.seed:other:decl:x",
        };

        var act = async () => await manager.MigrateDefinedCronJobs(_Owner, [foreign], AbortToken);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*not owned by seed owner*");
    }

    [Fact]
    public async Task should_rewrite_the_stored_arguments_once_when_the_declared_arguments_change()
    {
        await using var first = _CreateHost(options =>
            options.SeedRecurringJob("daily-us", new ReportArgs("us"), _DailyCron)
        );
        var store = _Store(first);
        await _RunSeedAsync(first);
        var id = await _DeclarationIdAsync(store, "daily-us");
        var created = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        await using var second = _CreateHost(
            options => options.SeedRecurringJob("daily-us", new ReportArgs("us-east"), _DailyCron),
            store
        );

        await _RunSeedAsync(second);

        var rewritten = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        _Region(rewritten).Should().Be("us-east", "code wins on the arguments");
        rewritten.ContractVersion.Should().Be("3");
        rewritten.ScheduleRevision.Should().Be(created.ScheduleRevision + 1);
        rewritten.Expression.Should().Be(_DailyCron);

        await _RunSeedAsync(second);

        var unchanged = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        unchanged
            .ScheduleRevision.Should()
            .Be(rewritten.ScheduleRevision, "the restored arguments match the declaration");
        unchanged.UpdatedAt.Should().Be(rewritten.UpdatedAt);
    }

    [Fact]
    public async Task should_not_rewrite_arguments_a_host_with_other_serializer_settings_stored()
    {
        await using var compressing = _CreateHost(options =>
            options
                .UseGZipCompression()
                .ConfigureRequestJsonOptions(json => json.WriteIndented = true)
                .SeedRecurringJob("daily-us", new ReportArgs("us"), _DailyCron)
        );
        var store = _Store(compressing);
        await _RunSeedAsync(compressing);
        var id = await _DeclarationIdAsync(store, "daily-us");
        var stored = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        await using var plain = _CreateHost(
            options => options.SeedRecurringJob("daily-us", new ReportArgs("us"), _DailyCron),
            store
        );

        await _RunSeedAsync(plain);

        var reseeded = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        reseeded.Request.Should().Equal(stored.Request, "the same arguments compare equal however they were written");
        reseeded.ScheduleRevision.Should().Be(stored.ScheduleRevision);
    }

    [Fact]
    public async Task should_leave_the_payload_and_version_of_an_attribute_cron_row_unchanged()
    {
        await using var host = _CreateHost(_ => { });
        var store = _Store(host);
        await _RunSeedAsync(host);
        var row = (
            await store.GetCronJobsAsync(
                x => x.InitIdentifier == $"headless.jobs.seed:{_Owner}:cron:{_NightlyFunction}",
                AbortToken
            )
        ).Single();
        var edited = await _EditAsync(store, row.Id, x =>
        {
            x.Request = [.. "{\"edited\":true}"u8];
            x.ContractVersion = "9";
        });

        await _RunSeedAsync(host);

        var reseeded = (await store.GetCronJobByIdAsync(row.Id, AbortToken))!;
        reseeded.Request.Should().Equal(edited.Request, "an attribute cron declares no arguments to restore");
        reseeded.ContractVersion.Should().Be("9");
        reseeded.ScheduleRevision.Should().Be(edited.ScheduleRevision);
    }

    [Fact]
    public async Task should_rewrite_the_contract_version_once_when_it_changes_with_unchanged_arguments()
    {
        var provider = _Create();
        byte[] request = [.. "{\"Region\":\"us\"}"u8];
        var hash = _CanonicalHash("{\"Region\":\"us\"}");
        await provider.MigrateDefinedCronJobsAsync(_Owner, [_Declaration("daily-us", request, hash, "1")], AbortToken);
        var id = _Declaration("daily-us", request, hash, "1").Id;
        var created = (await provider.GetCronJobByIdAsync(id, AbortToken))!;

        await provider.MigrateDefinedCronJobsAsync(_Owner, [_Declaration("daily-us", request, hash, "2")], AbortToken);

        var relabelled = (await provider.GetCronJobByIdAsync(id, AbortToken))!;
        relabelled.ContractVersion.Should().Be("2");
        relabelled.Request.Should().Equal(request);
        relabelled.ScheduleRevision.Should().Be(created.ScheduleRevision + 1);

        await provider.MigrateDefinedCronJobsAsync(_Owner, [_Declaration("daily-us", request, hash, "2")], AbortToken);

        (await provider.GetCronJobByIdAsync(id, AbortToken))!
            .ScheduleRevision.Should()
            .Be(relabelled.ScheduleRevision, "the stored version already matches");
    }

    [Fact]
    public async Task should_compare_declared_arguments_by_canonical_form_not_bytes()
    {
        var provider = _Create();
        byte[] written = [.. "{ \"b\": [1, 2.50, {\"y\": null, \"x\": true}],\n  \"a\": \"\\u0065u\" }"u8];
        var hash = _CanonicalHash("{\"a\":\"eu\",\"b\":[1,2.50,{\"x\":true,\"y\":null}]}");
        await provider.MigrateDefinedCronJobsAsync(_Owner, [_Declaration("daily-eu", written, hash)], AbortToken);
        var id = _Declaration("daily-eu", written, hash).Id;
        var created = (await provider.GetCronJobByIdAsync(id, AbortToken))!;
        byte[] compact = [.. "{\"a\":\"eu\",\"b\":[1,2.50,{\"x\":true,\"y\":null}]}"u8];

        await provider.MigrateDefinedCronJobsAsync(_Owner, [_Declaration("daily-eu", compact, hash)], AbortToken);

        var reseeded = (await provider.GetCronJobByIdAsync(id, AbortToken))!;
        reseeded.Request.Should().Equal(written, "member order, whitespace, and escapes are not arguments");
        reseeded.ScheduleRevision.Should().Be(created.ScheduleRevision);
    }

    [Fact]
    public async Task should_restore_a_drifted_declaration_once_when_seeds_run_concurrently()
    {
        var provider = _Create();
        byte[] request = [.. "{\"region\":\"eu\"}"u8];
        var declared = _Declaration("daily-eu", request, _CanonicalHash("{\"region\":\"eu\"}"));
        await provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);
        await _EditAsync(provider, declared.Id, x => x.Expression = _RuntimeExpression);
        var beforeSeed = (await provider.GetCronJobByIdAsync(declared.Id, AbortToken))!;
        using var start = new Barrier(16);

        await Task.WhenAll(
            Enumerable
                .Range(0, 16)
                .Select(_ =>
                    Task.Run(
                        () =>
                        {
                            start.SignalAndWait(AbortToken);
                            return provider.MigrateDefinedCronJobsAsync(_Owner, [declared], AbortToken);
                        },
                        AbortToken
                    )
                )
        );

        var reseeded = (await provider.GetCronJobByIdAsync(declared.Id, AbortToken))!;
        reseeded.Expression.Should().Be(_DailyCron);
        reseeded
            .ScheduleRevision.Should()
            .Be(beforeSeed.ScheduleRevision + 1, "a seed that takes the lock after the restore sees no drift");
    }

    private static CronSeedDefinition _Declaration(
        string key,
        byte[] request,
        string requestHash,
        string contractVersion = JobContract.InitialVersion
    )
    {
        return CronSeedDefinition.ForDeclaration(
            _Owner,
            key,
            _ReportFunction,
            _DailyCron,
            MissedRunPolicy.Coalesce,
            JobsRecoveryDefaults.MissedRunGraceSeconds,
            CronOverlapPolicy.Allow,
            requestHash,
            contractVersion: contractVersion,
            request: request
        );
    }

    // The canonical-hash contract of a seed entry, computed here from hand-written canonical JSON rather than by the
    // code under test.
    private static string _CanonicalHash(string canonicalJson)
    {
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
    }

    private static async Task<Guid> _DeclarationIdAsync(IJobPersistenceProvider store, string key)
    {
        var rows = await store.GetCronJobsAsync(
            x => x.InitIdentifier == $"headless.jobs.seed:{_Owner}:decl:{key}",
            AbortToken
        );

        return rows.Single().Id;
    }

    private static string? _Region(CronJobEntity row)
    {
        return JsonSerializer.Deserialize<ReportArgs>(row.Request!, _ReadJson)?.Region;
    }

    private static IJobPersistenceProvider _Store(ServiceProvider host)
    {
        return host.GetRequiredService<IJobPersistenceProvider>();
    }

    private static Task _RunSeedAsync(ServiceProvider host)
    {
        return host.GetRequiredService<JobsSeeder>().SeedAsync(AbortToken);
    }

    private static async Task _ValidateStartupAsync(ServiceProvider host)
    {
        foreach (var validator in host.GetServices<IHeadlessStartupValidator>())
        {
            await validator.ValidateAsync(AbortToken);
        }
    }

    /// <summary>
    /// A host of the app under test. Passing <paramref name="store"/> shares another host's store, which is how a test
    /// changes what the app declares between two seeds, or seeds as a second app.
    /// </summary>
    private static ServiceProvider _CreateHost(
        Action<JobsOptionsBuilder> configure,
        IJobPersistenceProvider? store = null,
        Dictionary<string, string?>? configuration = null
    )
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(
            new ConfigurationBuilder().AddInMemoryCollection(configuration ?? []).Build()
        );
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddHeadlessJobs(options =>
        {
            options.DisableBackgroundServices().DisableStartupInitialization().AddModule<SeedJobsModule>();
            options.SeedOwner(_Owner);
            configure(options);
        });

        if (store is not null)
        {
            services.AddSingleton(store);
        }

        return services.BuildServiceProvider();
    }

    public sealed record ReportArgs(string Region);

    public sealed record UnregisteredArgs(int Value);

    public sealed class ReportJob : IJob<ReportArgs>
    {
        public ValueTask<Result> ExecuteAsync(JobContext<ReportArgs> context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class NightlyJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class UnregisteredJob : IJob
    {
        public ValueTask<Result> ExecuteAsync(JobContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(Result.Success);
    }

    public sealed class SeedJobsModule : IJobsModule
    {
        private SeedJobsModule() { }

        static void IJobsModule.Register(JobsCatalogBuilder catalog)
        {
            catalog.AddFunctions(
                new Dictionary<string, JobFunctionRegistration>(StringComparer.Ordinal)
                {
                    [_ReportFunction] = new()
                    {
                        CronExpression = "",
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                        JobType = typeof(ReportJob),
                    },
                    [_NightlyFunction] = new()
                    {
                        CronExpression = _NightlyAttributeCron,
                        FailurePolicy = static () => new NoRetryFailurePolicy(),
                        Priority = JobPriority.Normal,
                        Delegate = static (_, _, _) => Task.FromResult(Result.Success),
                        MaxConcurrency = 0,
                        JobType = typeof(NightlyJob),
                    },
                }
            );
            catalog.AddRequestTypes(
                new Dictionary<string, (string, Type)>(StringComparer.Ordinal)
                {
                    [_ReportFunction] = (typeof(ReportArgs).FullName!, typeof(ReportArgs)),
                }
            );
            catalog.AddDescriptors(
                new Dictionary<string, JobFunctionDescriptor>(StringComparer.Ordinal)
                {
                    [_ReportFunction] = new(_ReportFunction, typeof(ReportArgs), "", JobPriority.Normal, 0, "3"),
                    [_NightlyFunction] = new(_NightlyFunction, null, _NightlyAttributeCron, JobPriority.Normal, 0),
                }
            );
        }
    }

    private static async Task<CronJobEntity> _EditAsync(
        IJobPersistenceProvider store,
        Guid id,
        Action<CronJobEntity> mutate
    )
    {
        var row = (await store.GetCronJobByIdAsync(id, AbortToken))!;
        mutate(row);
        (await store.UpdateCronJobsAsync([row], AbortToken)).Should().Be(1);

        return row;
    }

    private static CronJobOccurrenceEntity _Occurrence(Guid cronJobId, JobStatus status, int minuteOffset = 0) =>
        new()
        {
            Id = Guid.NewGuid(),
            CronJobId = cronJobId,
            ScheduledAt = _Now.AddMinutes(minuteOffset),
            Status = status,
            Lease =
                status == JobStatus.InProgress ? TestLeases.Held("node-a@incarnation", _Now.AddMinutes(5)) : default,
            CreatedAt = _Now,
            UpdatedAt = _Now,
        };

    private static CronJobEntity _RuntimeRow(Guid? id = null) =>
        new()
        {
            Id = id ?? Guid.NewGuid(),
            Function = _Function,
            Expression = _RuntimeExpression,
            CreatedAt = _Now,
            UpdatedAt = _Now,
            Request = [],
        };

    private static CronSeedDefinition _CronSeed(string owner, string function) =>
        CronSeedDefinition.ForCronFunction(
            owner,
            function,
            _SeededExpression,
            MissedRunPolicy.Coalesce,
            JobsRecoveryDefaults.MissedRunGraceSeconds,
            CronOverlapPolicy.Allow
        );

    private static Task _SeedAsync(JobsInMemoryPersistenceProvider provider, string owner, string[] functions) =>
        provider.MigrateDefinedCronJobsAsync(
            owner,
            [.. functions.Select(function => _CronSeed(owner, function))],
            AbortToken
        );

    private static JobsInMemoryPersistenceProvider _Create()
    {
        var services = new ServiceCollection();
        services.AddHeadlessGuidGenerator();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider(_Now));
        services.AddSingleton(new SchedulerOptionsBuilder { NodeId = "node-a@incarnation" });
        return new JobsInMemoryPersistenceProvider(services.BuildServiceProvider());
    }
}
