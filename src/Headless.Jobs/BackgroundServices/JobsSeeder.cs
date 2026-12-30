// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using Headless.DistributedLocks;
using Headless.Hosting;
using Headless.Jobs.Internal;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Headless.Jobs.BackgroundServices;

/// <summary>
/// Writes the code-declared cron jobs into the store, then runs the application's <c>UseJobsSeeder</c> delegates. It
/// runs only when the application opts in: the deployment's <c>seed</c> verb, or <c>AddDeployStepsOnStartup</c>, whose
/// startup seeding finishes before the scheduler's activation barrier opens.
/// </summary>
/// <remarks>
/// The code-declared crons are the <c>[Job(Cron)]</c> crons and the <c>SeedRecurringJob</c> declarations, reconciled as
/// one set. The seed is what applies a changed cron expression or time zone, retires a removed cron and its pending
/// occurrences, and creates a new cron's row. It reconciles only the rows of this host's seed owner, and each row
/// carries a deterministic id derived from the owner and the function or declaration key, so concurrent seeds of one
/// owner converge on one row.
/// </remarks>
internal sealed class JobsSeeder(
    IServiceProvider serviceProvider,
    JobFunctionRegistry functionRegistry,
    ILogger<JobsSeeder> logger,
    TimeSpan? seedLockWait = null
) : ISeeder
{
    // Longer than the lease, so a lease a crashed run left behind expires inside the wait instead of failing the seed.
    internal static readonly TimeSpan DefaultSeedLockWait =
        JobsKeys.GuardAcquireOptions.TimeUntilExpires!.Value + TimeSpan.FromSeconds(30);

    private readonly DistributedLockAcquireOptions _seedLockOptions = new()
    {
        AcquireTimeout = seedLockWait ?? DefaultSeedLockWait,
        TimeUntilExpires = JobsKeys.GuardAcquireOptions.TimeUntilExpires,
        Monitoring = LockMonitoringMode.None,
    };

    public string Name => "Jobs";

    public async Task SeedAsync(CancellationToken cancellationToken)
    {
        var executionContext = serviceProvider.GetRequiredService<JobsExecutionContext>();
        var schedulerOptions = serviceProvider.GetRequiredService<SchedulerOptionsBuilder>();
        var options = executionContext.OptionsSeeding;

        await SeedDefinedCronJobsAsync(schedulerOptions, options, cancellationToken).ConfigureAwait(false);

        // Each seeder runs inside its own scope. A consumer-supplied seeder commonly resolves the scoped
        // ITimeJobManager/ICronJobManager/IJobScheduler facades.
        if (options?.TimeSeederAction is not null)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            await options.TimeSeederAction(scope.ServiceProvider).ConfigureAwait(false);
        }

        if (options?.CronSeederAction is not null)
        {
            await using var scope = serviceProvider.CreateAsyncScope();
            await options.CronSeederAction(scope.ServiceProvider).ConfigureAwait(false);
        }
    }

    // Internal (not private) is the codebase's standard InternalsVisibleTo test seam: the guard unit test constructs
    // the seeder and calls this directly.
    internal async Task SeedDefinedCronJobsAsync(
        SchedulerOptionsBuilder schedulerOptions,
        IJobsOptionsSeeding? options,
        CancellationToken cancellationToken
    )
    {
        var seedOwner = options?.SeedOwner ?? JobsSeedId.DefaultOwner;

        // Its own scope, like the TimeSeederAction/CronSeederAction seeders, against a scoped resolution creeping into
        // this path (IInternalJobManager itself is singleton today).
        await using var scope = serviceProvider.CreateAsyncScope();
        var scopedProvider = scope.ServiceProvider;
        var internalJobsManager = scopedProvider.GetRequiredService<IInternalJobManager>();

        // Resolve the per-definition knobs HERE rather than in the provider, so every node seeds the same values: if
        // each provider resolved them from local configuration, two nodes could disagree about whether the same
        // instant misfired.
        IEnumerable<CronSeedDefinition> attributeSeeds =
            options?.SeedDefinedCronJobs == false
                ? []
                : functionRegistry
                    .Functions.Where(x => !string.IsNullOrEmpty(x.Value.CronExpression))
                    .Select(x =>
                        _ToSeed(
                            seedOwner,
                            x.Key,
                            x.Value,
                            schedulerOptions,
                            scopedProvider
                                .GetRequiredService<CronScheduleCache>()
                                .ComputeEvaluationFingerprint(x.Value.TimeZoneId),
                            functionRegistry.Descriptors[x.Key].ContractVersion,
                            functionRegistry.GetFlattenedFailurePolicy(x.Key)
                        )
                    );

        // Every entry is built before the store is touched, so a declaration that cannot be built fails the seed with
        // nothing written. The reconcile then runs even when the list is empty: that is what deletes this owner's rows
        // for crons and declarations the app no longer makes.
        CronSeedDefinition[] functionsToSeed =
        [
            .. attributeSeeds,
            .. _ToDeclarationSeeds(
                seedOwner,
                options?.RecurringJobDeclarations ?? [],
                schedulerOptions,
                scopedProvider
            ),
        ];

        // No lock configured (default): run the seed directly. Seeded rows carry a DETERMINISTIC primary key derived
        // from the seed owner and the function or declaration key, so simultaneous first-boot on N nodes converges on a
        // single row (PK dedup) — no duplicate schedules even without the lock. The optional lock below only removes the
        // redundant N-node scan/write storm; it is never the correctness boundary — per-row predicates,
        // cluster/node@incarnation ownership, and per-job leases are.
        if (!schedulerOptions.UseStorageLock)
        {
            await _ReconcileAsync(
                    scopedProvider,
                    internalJobsManager,
                    seedOwner,
                    functionsToSeed,
                    options,
                    cancellationToken
                )
                .ConfigureAwait(false);
            return;
        }

        IDistributedLease? lease;
        try
        {
            // Resolve the keyed lock lazily INSIDE the try (not via constructor injection) so a consumer factory that
            // throws at resolution — e.g. UseDistributedLock(sp => sp.GetRequiredService<IDistributedLock>()) when no
            // provider is registered — is logged as an acquire fault like any other.
            var lockProvider = scopedProvider.GetRequiredKeyedService<IDistributedLock>(JobsKeys.LockProvider);
            lease = await lockProvider
                .TryAcquireAsync(JobsKeys.CronSeedMigration, _seedLockOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host-shutdown / caller cancellation (our own token tripped) must propagate — do not swallow it as a skip.
            throw;
        }
        catch (Exception ex)
        {
            // A lock-store fault, including a provider that surfaces an internal timeout as an
            // OperationCanceledException while our token is not cancelled, fails the seed. The seed runs once per
            // deployment (the seed verb) or per opted-in start, so nothing retries a skipped seed: reporting success
            // would leave the cron rows stale with no failed step to show for it.
            logger.CronSeedMigrationLockAcquireFailed(ex);
            throw;
        }

        if (lease is null)
        {
            // The seed runs once per deployment, so nothing retries a skipped one: a lock still held after the wait
            // (another seed that outlived its lease, or a stuck one) fails the step instead of reporting success over
            // stale cron rows.
            logger.CronSeedMigrationLockTimedOut(_seedLockOptions.AcquireTimeout!.Value);

            throw new InvalidOperationException(
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"The '{JobsKeys.CronSeedMigrationResource}' lock was still held after {_seedLockOptions.AcquireTimeout.Value.TotalSeconds:F0}s, so the cron seed did not run. Another seed is running or did not release it; run 'seed' again once it finishes."
                )
            );
        }

        await using (lease.ConfigureAwait(false))
        {
            await _ReconcileAsync(
                    scopedProvider,
                    internalJobsManager,
                    seedOwner,
                    functionsToSeed,
                    options,
                    cancellationToken
                )
                .ConfigureAwait(false);
        }
    }

    // Policies are written before the cron rows that name them, and retired ones are deleted after those rows stopped
    // naming them.
    private static async Task _ReconcileAsync(
        IServiceProvider scopedProvider,
        IInternalJobManager internalJobsManager,
        string seedOwner,
        CronSeedDefinition[] seeds,
        IJobsOptionsSeeding? options,
        CancellationToken cancellationToken
    )
    {
        var provider = scopedProvider.GetRequiredService<IJobPersistenceProvider>();
        var declared = options?.SchedulePolicyDeclarations ?? [];
        var cron = scopedProvider.GetRequiredService<CronScheduleCache>();

        if (declared.Count != 0)
        {
            var now = scopedProvider.GetRequiredService<TimeProvider>().GetUtcNow();
            var dateProviders = scopedProvider.GetServices<IScheduleDateProvider>().ToArray();
            var policies = new List<SchedulePolicy>(declared.Count);

            foreach (var policy in declared)
            {
                policies.Add(
                    await SchedulePolicyDates
                        .MaterializeAsync(policy, dateProviders, now, cancellationToken)
                        .ConfigureAwait(false)
                );
            }

            await provider
                .ChangeSchedulePoliciesAsync(
                    state => SchedulePolicyPlanner.Upsert(state, policies, seedOwner, cron),
                    cancellationToken
                )
                .ConfigureAwait(false);
        }

        // A definition's fingerprint covers the zones its policy reads, which the stored policies decide.
        var calendars = new ScheduleCalendars(provider);

        for (var i = 0; i < seeds.Length; i++)
        {
            if (seeds[i].SchedulePolicyName is { } policyName)
            {
                var calendar = await calendars.GetAsync(policyName, cancellationToken).ConfigureAwait(false);
                seeds[i] = seeds[i] with
                {
                    EvaluationFingerprint = cron.ComputeEvaluationFingerprint(seeds[i].TimeZoneId, calendar),
                };
            }
        }

        await internalJobsManager.MigrateDefinedCronJobs(seedOwner, seeds, cancellationToken).ConfigureAwait(false);

        var declaredNames = declared.Select(x => x.Name).ToHashSet(StringComparer.Ordinal);
        var stored = await provider.GetSchedulePoliciesAsync(cancellationToken).ConfigureAwait(false);
        var retired = stored
            .Policies.Where(x =>
                string.Equals(x.SeedOwner, seedOwner, StringComparison.Ordinal) && !declaredNames.Contains(x.Name)
            )
            .Select(x => x.Name)
            .ToArray();

        if (retired.Length != 0)
        {
            await provider
                .ChangeSchedulePoliciesAsync(state => SchedulePolicyPlanner.Retire(state, retired), cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Resolves one declared function's knobs — attribute value, else the scheduler-wide default — and rejects any
    /// that a hand-written registration could still carry out of range; the source generator already rejects them for
    /// attributes. The retries come from the job's resolved failure policy, flattened the same way a scheduling call
    /// stores them.
    /// </summary>
    private static CronSeedDefinition _ToSeed(
        string seedOwner,
        string function,
        JobFunctionRegistration registration,
        SchedulerOptionsBuilder schedulerOptions,
        string evaluationFingerprint,
        string contractVersion,
        (int Retries, TimeSpan[]? RetryDelays) flattenedFailurePolicy
    )
    {
        var (onMissedRun, graceSeconds, onOverlap) = CronCreationPolicies.Resolve(
            function,
            registration,
            options: null,
            schedulerOptions
        );
        var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
            registration.Culture,
            registration.UICulture,
            captureAmbient: false
        );

        return CronSeedDefinition.ForCronFunction(
            seedOwner,
            function,
            registration.CronExpression,
            onMissedRun,
            graceSeconds,
            onOverlap,
            evaluationFingerprint,
            contractVersion,
            registration.TimeZoneId,
            flattenedFailurePolicy.Retries,
            flattenedFailurePolicy.RetryDelays,
            culture,
            uiCulture
        );
    }

    /// <summary>
    /// Builds one entry per declaration. The declaration's own recurring options win, as they do for a
    /// <c>ScheduleRecurringAsync</c> call, over the job's <c>[Job]</c> values and the scheduler defaults.
    /// </summary>
    /// <exception cref="InvalidOperationException">A declaration names a job this host does not register.</exception>
    private CronSeedDefinition[] _ToDeclarationSeeds(
        string seedOwner,
        IReadOnlyList<RecurringJobDeclaration> declarations,
        SchedulerOptionsBuilder schedulerOptions,
        IServiceProvider scopedProvider
    )
    {
        if (declarations.Count == 0)
        {
            return [];
        }

        var policies = scopedProvider.GetRequiredService<JobSchedulingPolicies>();
        var serializationOptions = scopedProvider.GetRequiredService<JobsRequestSerializationOptions>();
        var scheduleCache = scopedProvider.GetRequiredService<CronScheduleCache>();
        var configuration = scopedProvider.GetService<IConfiguration>();
        var seeds = new CronSeedDefinition[declarations.Count];

        for (var i = 0; i < declarations.Count; i++)
        {
            var declaration = declarations[i];

            if (declaration.Workflow is { } workflow)
            {
                seeds[i] = _ToWorkflowSeed(
                    seedOwner,
                    declaration,
                    workflow,
                    schedulerOptions,
                    scopedProvider,
                    configuration
                );
                continue;
            }

            var descriptor = declaration.TryResolve(functionRegistry, out var error)
                ?? throw new InvalidOperationException(error);
            var function = descriptor.FunctionName;
            var (onMissedRun, graceSeconds, onOverlap) = CronCreationPolicies.Resolve(
                function,
                functionRegistry.Functions.GetValueOrDefault(function),
                declaration.Options,
                schedulerOptions
            );
            var resolved = policies.ResolveRecurring(descriptor, declaration.Options);
            var options = declaration.Options;
            var request = descriptor.RequestType is null ? null : declaration.SerializeRequest(serializationOptions);
            // The seed compares this hash with the stored payload's to decide whether the arguments drifted. Hashing
            // the canonical form, not the bytes, keeps hosts that serialize the same arguments differently, or compress
            // them, from rewriting each other's row on every seed.
            var requestHash = JobsHelper.TryComputeCanonicalRequestHash(request ?? [])
                ?? throw new InvalidOperationException(
                    $"The arguments of the recurring job declaration '{declaration.Key}' did not serialize to valid JSON."
                );

            var (culture, uiCulture) = JobCultureValidation.ResolveForSchedule(
                options?.Culture,
                options?.UICulture,
                captureAmbient: false
            );

            seeds[i] = CronSeedDefinition.ForDeclaration(
                seedOwner,
                declaration.Key,
                function,
                JobFunctionRegistryBuilder.ResolveCronExpression(declaration.CronExpression, configuration),
                onMissedRun,
                graceSeconds,
                onOverlap,
                requestHash,
                scheduleCache.ComputeEvaluationFingerprint(options?.TimeZoneId),
                descriptor.ContractVersion,
                options?.TimeZoneId,
                resolved.Retries ?? 0,
                resolved.RetryDelays,
                request,
                options?.Description,
                resolved.OnNodeDeath ?? NodeDeathPolicy.Retry,
                options?.CorrelationId,
                options?.CausationId,
                culture,
                uiCulture
            ) with
            {
                SchedulePolicyName = options?.SchedulePolicyName,
            };
        }

        return seeds;
    }

    private CronSeedDefinition _ToWorkflowSeed(
        string seedOwner,
        RecurringJobDeclaration declaration,
        JobWorkflow workflow,
        SchedulerOptionsBuilder schedulerOptions,
        IServiceProvider scopedProvider,
        IConfiguration? configuration
    )
    {
        var options = declaration.Options;
        var compiled = scopedProvider.GetRequiredService<JobScheduler>().CompileRecurringWorkflow(workflow, options);
        var root = compiled.Root;
        var (onMissedRun, graceSeconds, onOverlap) = CronCreationPolicies.Resolve(
            root.Function,
            functionRegistry.Functions.GetValueOrDefault(root.Function),
            options,
            schedulerOptions
        );
        // A root without arguments stores no payload; the empty payload hashes like any other.
        var requestHash = RecurringWorkflowTemplateHash.Of(root.Request ?? [])!;

        return CronSeedDefinition.ForDeclaration(
            seedOwner,
            declaration.Key,
            root.Function,
            JobFunctionRegistryBuilder.ResolveCronExpression(declaration.CronExpression, configuration),
            onMissedRun,
            graceSeconds,
            onOverlap,
            requestHash,
            scopedProvider.GetRequiredService<CronScheduleCache>().ComputeEvaluationFingerprint(options?.TimeZoneId),
            root.ContractVersion,
            options?.TimeZoneId,
            root.Retries,
            root.RetryDelays,
            root.Request,
            options?.Description,
            root.OnNodeDeath,
            root.CorrelationId,
            root.CausationId,
            root.Culture,
            root.UICulture
        ) with
        {
            WorkflowTemplate = compiled.Template,
            WorkflowTemplateHash = compiled.Hash,
            SchedulePolicyName = options?.SchedulePolicyName,
        };
    }
}
