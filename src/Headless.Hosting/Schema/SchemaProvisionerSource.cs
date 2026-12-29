// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Hosting.Schema;

/// <summary>
/// Offers every registered schema contribution as one resource provisioner, so <c>resources provision</c> applies the same
/// steps the deploy script holds, export-only contributions included.
/// </summary>
internal sealed partial class SchemaProvisionerSource(
    IEnumerable<SchemaContribution> contributions,
    IOptions<SchemaRunnerOptions> options,
    ILogger<SchemaRunner>? logger = null,
    TimeProvider? timeProvider = null
) : IResourceProvisionerSource
{
    public async Task<IReadOnlyList<IResourceProvisioner>> GetProvisionersAsync(CancellationToken cancellationToken)
    {
        // The runner applies a feature registered twice for one schema of one database once; so does the provisioner list.
        var seen =
            new Dictionary<(string Dialect, string Database, string Schema, string Feature), SchemaContribution>();
        var distinct = new List<(SchemaContribution Contribution, string Database)>();

        foreach (var contribution in contributions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var identity = await contribution.GetDatabaseIdentityAsync().ConfigureAwait(false);
            var key = (contribution.Dialect.Name, identity, contribution.Schema, contribution.Feature);

            if (seen.TryGetValue(key, out var existing))
            {
                SchemaRunner.EnsureSameDefinition(existing, contribution);

                continue;
            }

            seen.Add(key, contribution);
            distinct.Add((contribution, identity));
        }

        // The same feature in the same schema of two databases (an additional outbox on its own database, say) would
        // otherwise share one name, and '--name' could not tell them apart; only those names carry the database.
        var shared = distinct
            .GroupBy(x => SchemaContributionProvisioner.BaseName(x.Contribution), StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Skip(1).Any())
            .Select(g => g.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // One verify pass per (dialect, database) group answers every non-export-only provisioner on that database:
        // a host start still reads each schema's history once per database while keeping dialects and filtered
        // 'resources verify --name' calls isolated from other databases.
        var runnerOptions = options.Value;
        var verifications = distinct
            .Where(static x => !x.Contribution.ExportOnly)
            .GroupBy(static x => (x.Contribution.Dialect.Name, x.Database))
            .ToDictionary(
                static g => g.Key,
                g => new HostVerification(
                    new SchemaRunner(
                        g.Select(static x => x.Contribution),
                        logger,
                        timeProvider,
                        runnerOptions.LockTimeout,
                        runnerOptions.CommandTimeout
                    ),
                    logger
                )
            );

        return
        [
            .. distinct.Select(x => new SchemaContributionProvisioner(
                x.Contribution,
                runnerOptions,
                logger,
                timeProvider,
                shared.Contains(SchemaContributionProvisioner.BaseName(x.Contribution)) ? x.Database : null,
                !x.Contribution.ExportOnly
                && verifications.TryGetValue((x.Contribution.Dialect.Name, x.Database), out var verification)
                    ? verification
                    : null
            )),
        ];
    }

    /// <summary>One database group's verify pass, shared by the provisioners of one lookup until invalidated.</summary>
    internal sealed partial class HostVerification(SchemaRunner runner, ILogger? logger)
    {
        private readonly Lock _gate = new();
        private VerificationPass? _pass;

        public async Task<IReadOnlyList<SchemaMismatch>> GetAsync(object consumer, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            VerificationPass pass;
            bool started;

            lock (_gate)
            {
                if (
                    _pass is { IsFaultedOrCanceled: false } existing
                    && (!existing.Completed || !existing.Consumers.Contains(consumer))
                )
                {
                    pass = existing;
                    started = false;
                }
                else
                {
#pragma warning disable CA2000 // False positive: the pass owns the CTS and disposes it when _RunPassAsync finishes.
                    pass = new VerificationPass(new CancellationTokenSource());
#pragma warning restore CA2000
                    _pass = pass;
                    started = true;
                }

                pass.Consumers.Add(consumer);

                if (!pass.Disposed)
                {
                    pass.Waiters++;
                }
            }

            if (started)
            {
                _ = _RunPassAsync(pass);
            }

            try
            {
                return await pass.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                _Leave(pass);

                throw;
            }
        }

        public void Invalidate()
        {
            lock (_gate)
            {
                _pass = null;
            }
        }

        private async Task _RunPassAsync(VerificationPass pass)
        {
            IReadOnlyList<SchemaMismatch>? mismatches = null;
            Exception? failure = null;
            var canceled = false;
            var canceledToken = pass.Cancellation.Token;

            try
            {
                // Forced yielding keeps completion cleanup off the thread that cancels pass.Cancellation.
                mismatches = await _RunAsync(canceledToken).ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
            }
            catch (OperationCanceledException exception)
            {
                canceled = true;
                canceledToken = exception.CancellationToken;
            }
#pragma warning disable CA1031 // False positive: the failure is propagated to every caller waiting on the shared pass.
            catch (Exception exception)
#pragma warning restore CA1031
            {
                failure = exception;
            }

            lock (_gate)
            {
                pass.Completed = true;
                pass.IsFaultedOrCanceled = canceled || failure is not null;

                // Clear a canceled or faulted pass before resuming waiters so retries start a fresh pass.
                if (pass.IsFaultedOrCanceled && ReferenceEquals(_pass, pass))
                {
                    _pass = null;
                }

                pass.Cancellation.Dispose();
                pass.Disposed = true;
            }

            if (failure is not null)
            {
                pass.Completion.TrySetException(failure);
            }
            else if (mismatches is not null)
            {
                pass.Completion.TrySetResult(mismatches);
            }
            else
            {
                pass.Completion.TrySetCanceled(canceledToken);
            }
        }

        private void _Leave(VerificationPass pass)
        {
            lock (_gate)
            {
                if (pass.Disposed || --pass.Waiters > 0)
                {
                    return;
                }

                if (ReferenceEquals(_pass, pass))
                {
                    _pass = null;
                }
            }

            // Cancel outside _gate so cancellation callbacks never run while holding the lock.
            try
            {
                pass.Cancellation.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pass completed and disposed its CTS before cancellation ran.
            }
        }

        private async Task<IReadOnlyList<SchemaMismatch>> _RunAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<SchemaMismatch> mismatches;

            try
            {
                // RunAsync(Verify) records fatal mismatches as a failed pass in OpenTelemetry traces and metrics.
                mismatches = await runner.RunAsync(SchemaRunnerMode.Verify, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaRunnerException ex) when (ex.Mismatches.Count > 0)
            {
                mismatches = ex.AllMismatches ?? ex.Mismatches;
            }

            if (logger is not null)
            {
                foreach (var unknown in mismatches.Where(static m => m.Kind == SchemaMismatchKind.Unknown))
                {
                    LogUnknownStep(logger, unknown.Schema, unknown.Feature, unknown.Version);
                }
            }

            return mismatches;
        }

        private sealed class VerificationPass(CancellationTokenSource cancellation)
        {
            public CancellationTokenSource Cancellation { get; } = cancellation;

            public TaskCompletionSource<IReadOnlyList<SchemaMismatch>> Completion { get; } =
                new(TaskCreationOptions.RunContinuationsAsynchronously);

            public HashSet<object> Consumers { get; } = [with(ReferenceEqualityComparer.Instance)];

            public int Waiters { get; set; }

            public bool Completed { get; set; }

            public bool Disposed { get; set; }

            public bool IsFaultedOrCanceled { get; set; }
        }

        [LoggerMessage(
            EventId = 10,
            EventName = "SchemaRunnerUnknownStep",
            Level = LogLevel.Warning,
            Message = "Schema history of {Schema} records {Feature}/{Version}, which this host does not register; a newer deployment probably applied it."
        )]
        private static partial void LogUnknownStep(ILogger logger, string schema, string feature, string version);
    }
}

/// <summary>One feature's schema steps in one database, applied and verified by a runner of its own.</summary>
internal sealed class SchemaContributionProvisioner : IResourceProvisioner
{
    private readonly SchemaRunner _runner;
    private readonly SchemaContribution _contribution;
    private readonly SchemaProvisionerSource.HostVerification? _hostVerification;

    public SchemaContributionProvisioner(
        SchemaContribution contribution,
        SchemaRunnerOptions options,
        ILogger<SchemaRunner>? logger,
        TimeProvider? timeProvider,
        string? database = null,
        SchemaProvisionerSource.HostVerification? hostVerification = null
    )
    {
        _contribution = contribution;

        // Each (dialect, database) group owns its own HostVerification; export-only contributions verify through
        // their dedicated runner.
        _hostVerification = !contribution.ExportOnly ? hostVerification : null;

        // The deploy step applies what the deploy script holds: export-only marks what the host's own runner skips,
        // not what the deployment provisions.
        var deployed = new SchemaContribution(
            contribution.Feature,
            contribution.Dialect,
            contribution.CreateConnection,
            contribution.Schema,
            contribution.Steps,
            exportOnly: false,
            hostStateTables: contribution.HostStateTables,
            objects: contribution.Objects
        );

        _runner = new SchemaRunner([deployed], logger, timeProvider, options.LockTimeout, options.CommandTimeout);
        // A hash, not the identity itself: the identity holds the host name, and a name is printed to deploy logs.
        Name = database is null ? BaseName(contribution) : $"{BaseName(contribution)}@{_ShortHash(database)}";
    }

    private static string _ShortHash(string database) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)).AsSpan(0, 4));

    /// <summary>The resource's name before any database suffix: <c>{dialect}/{schema}/{feature}</c>.</summary>
    public static string BaseName(SchemaContribution contribution) =>
        $"{contribution.Dialect.Name}/{contribution.Schema}/{contribution.Feature}";

    public string Kind => SchemaRunner.ResourceKind;

    public string Name { get; }

    // Tables are what the host's own background services reach first, so a missing step stops the start. An export-only
    // contribution is deployed from the exported script and the host does not check it.
    public ResourceStartupCheck StartupCheck =>
        _contribution.ExportOnly ? ResourceStartupCheck.None : ResourceStartupCheck.FailStart;

    // Without declared objects the tables are unknown, so there is nothing this provisioner can safely purge or delete.
    public bool CanPurge => _contribution.Objects.Count > 0;

    public bool CanDelete => _contribution.Objects.Count > 0;

    public async Task ProvisionAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _runner.RunAsync(SchemaRunnerMode.Apply, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _hostVerification?.Invalidate();
        }
    }

    public async Task VerifyAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<SchemaMismatch> mismatches;

        if (_hostVerification is null)
        {
            try
            {
                mismatches = await _runner.RunAsync(SchemaRunnerMode.Verify, cancellationToken).ConfigureAwait(false);
            }
            catch (SchemaRunnerException ex) when (ex.Mismatches.Count > 0)
            {
                mismatches = ex.AllMismatches ?? ex.Mismatches;
            }
        }
        else
        {
            mismatches =
            [
                .. (await _hostVerification.GetAsync(this, cancellationToken).ConfigureAwait(false)).Where(m =>
                    string.Equals(m.Schema, _contribution.Schema, StringComparison.Ordinal)
                    && string.Equals(m.Feature, _contribution.Feature, StringComparison.Ordinal)
                ),
            ];
        }
        var missing = mismatches.Where(static m => m.Kind == SchemaMismatchKind.Missing).ToList();
        var changed = mismatches.Where(static m => m.Kind == SchemaMismatchKind.Checksum).ToList();

        if (changed.Count > 0)
        {
            throw new ResourceProvisioningException(
                $"Steps {_Versions(changed)} of {_contribution.Feature} were applied with different SQL than this "
                    + "build holds. A released step was edited: add a new step instead."
            );
        }

        if (missing.Count > 0)
        {
            throw new ResourceProvisioningException(
                $"Steps {_Versions(missing)} of {_contribution.Feature} are not applied. Run 'resources provision', or "
                    + "apply the exported schema script."
            );
        }
    }

    // Host-state tables keep their rows: the running host wrote them at startup or keeps them live, and never writes
    // them again. Sequences keep their position, so a generation they issue never repeats.
    public async Task PurgeAsync(CancellationToken cancellationToken)
    {
        await _runner.PurgeAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _runner.DeleteAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _hostVerification?.Invalidate();
        }
    }

    public async Task<IReadOnlyList<KeyValuePair<string, string>>> GetStatusAsync(CancellationToken cancellationToken)
    {
        var mismatches = await _runner.VerifyAsync(cancellationToken).ConfigureAwait(false);
        var missing = mismatches.Count(static m => m.Kind == SchemaMismatchKind.Missing);
        var changed = mismatches.Count(static m => m.Kind == SchemaMismatchKind.Checksum);
        var unknown = mismatches.Count(static m => m.Kind == SchemaMismatchKind.Unknown);
        var steps = _contribution.Steps.Count;

        return
        [
            new("steps", _Count(steps)),
            new("applied", _Count(steps - missing)),
            new("missing", _Count(missing)),
            new("changed", _Count(changed)),
            new("unknown", _Count(unknown)),
        ];
    }

    private static string _Versions(IEnumerable<SchemaMismatch> mismatches) =>
        string.Join(", ", mismatches.Select(static m => m.Version));

    private static string _Count(int value) => value.ToString(CultureInfo.InvariantCulture);
}
