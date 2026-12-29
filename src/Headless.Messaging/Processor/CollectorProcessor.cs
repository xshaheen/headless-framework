// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Headless.Checks;
using Headless.Coordination;
using Headless.Messaging.Internal;
using Headless.Messaging.Persistence;
using Headless.Messaging.Retry;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Headless.Messaging.Processor;

internal sealed class CollectorProcessor : IProcessor, IDisposable
{
    internal const string PrimaryDuty = "messaging.collector";
    internal const string OutboxDutyPrefix = PrimaryDuty + ":";

    private const int _ItemBatch = 1000;

    // An outbox name has no length limit, while a duty name must fit the election's; a longer name is replaced by its
    // hash, which every host derives the same way.
    private const int _ReadableOutboxNameLength = 64;

    private static readonly CleanupCategory[] _Categories =
    [
        CleanupCategory.Published,
        CleanupCategory.Received,
        CleanupCategory.InboxAudits,
        CleanupCategory.InboxReceipts,
    ];

    private readonly TimeSpan _delay = TimeSpan.FromSeconds(1);
    private readonly ILogger _logger;
    private readonly MessagingMetrics _metrics;
    private readonly IServiceProvider _serviceProvider;
    private readonly TimeProvider _timeProvider;

    private readonly string _publishedTableName;
    private readonly string _receivedTableName;
    private readonly TimeSpan _waitingInterval;
    private readonly int _maxBatchesPerRun;

    // One duty per store the collector cleans, keyed by duty name: every host sharing a store asks the same duty, and
    // each store is elected on its own so their cleanup spreads across hosts.
    private readonly Lock _dutyGate = new();
    private readonly Dictionary<string, IClusterDuty> _duties = [with(StringComparer.Ordinal)];
    private CancellationToken _stopToken;
    private CancellationTokenRegistration _stopRegistration;
    private bool _disposed;

    public CollectorProcessor(
        ILogger<CollectorProcessor> logger,
        IOptions<MessagingOptions> options,
        IServiceProvider serviceProvider
    )
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        _metrics = serviceProvider.GetService<MessagingMetrics>() ?? MessagingMetrics.Default;
        _timeProvider = serviceProvider.GetRequiredService<TimeProvider>();
        _waitingInterval = options.Value.CleanupInterval;
        _maxBatchesPerRun = options.Value.CleanupMaxBatchesPerRun;

        var tableNames = _serviceProvider.GetRequiredService<IStorageTableNames>();

        _publishedTableName = tableNames.GetPublishedTableName();
        _receivedTableName = tableNames.GetReceivedTableName();
    }

    public async Task ProcessAsync(ProcessingContext context)
    {
        try
        {
            _EnsureStopHook(context.CancellationToken);
            context.ThrowIfStopping();
            var cleanedOutbox = await _CollectAdditionalOutboxesAsync(context).ConfigureAwait(false);
            var cleanedPrimary = await _CollectPrimaryAsync(context).ConfigureAwait(false);

            // A host that holds no duty does no I/O in a pass, so with a zero interval it would spin; it waits at
            // least the batch pause instead. A host that cleaned keeps the configured cadence, zero included.
            var wait = cleanedOutbox || cleanedPrimary || _waitingInterval >= _delay ? _waitingInterval : _delay;

            await context.WaitAsync(wait).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (context.IsStopping)
        {
            // A stopped collector cleans nothing, so it stops publishing its duties and another host holds them at
            // their normal cadence instead of waiting out a takeover window.
            _WithdrawDuties();

            throw;
        }
    }

    public void Dispose()
    {
        CancellationTokenRegistration registration;
        lock (_dutyGate)
        {
            _disposed = true;
            registration = _stopRegistration;
            _stopRegistration = default;
            _stopToken = default;
        }

        registration.Dispose();
        _WithdrawDuties();
    }

    private async Task<bool> _CollectPrimaryAsync(ProcessingContext context)
    {
        var duty = _GetDuty(PrimaryDuty, primary: true, context.CancellationToken);

        if (!_ShouldRun(duty, context))
        {
            return false;
        }

        var storage = _serviceProvider.GetRequiredService<IDataStorage>();
        var cutoffs = await storage
            .GetInboxHistoryRetentionCutoffsAsync(context.CancellationToken)
            .ConfigureAwait(false);
        var time = _timeProvider.GetUtcNow();
        var rounds = 0;
        bool deletedInRound;

        // Freeze eligibility for this sweep so new history cannot keep extending it, and bound rounds per pass.
        do
        {
            deletedInRound = false;
            foreach (var category in _Categories)
            {
                context.ThrowIfStopping();
                var name = category.ToString();
                _logger.CollectingExpiredData(name);
                try
                {
                    var deletedCount = category switch
                    {
                        CleanupCategory.Published => await storage
                            .DeleteExpiresAsync(_publishedTableName, time, _ItemBatch, context.CancellationToken)
                            .ConfigureAwait(false),
                        CleanupCategory.Received => await storage
                            .DeleteExpiresAsync(_receivedTableName, time, _ItemBatch, context.CancellationToken)
                            .ConfigureAwait(false),
                        CleanupCategory.InboxAudits => await storage
                            .DeleteExpiredInboxAuditsAsync(cutoffs, _ItemBatch, context.CancellationToken)
                            .ConfigureAwait(false),
                        CleanupCategory.InboxReceipts => await storage
                            .DeleteExpiredInboxReceiptsAsync(cutoffs, _ItemBatch, context.CancellationToken)
                            .ConfigureAwait(false),
                        _ => throw new UnreachableException(),
                    };

                    if (deletedCount != 0)
                    {
                        deletedInRound = true;
                        _metrics.RecordRetentionDeleted(_CategoryTag(category), deletedCount);
                        _logger.ExpiredItemsDeleted(deletedCount, name);

                        await context.WaitAsync(_delay).ConfigureAwait(false);
                        context.ThrowIfStopping();
                    }
                }
                catch (Exception ex) when (!RetryHelper.IsCancellation(ex, context.CancellationToken))
                {
                    _logger.ExpiredDataDeleteFailed(ex, name, ex.Message);
                    throw;
                }
            }

            // Record progress only after every category in the round succeeded, so a category that keeps throwing
            // behind one that succeeded does not hide the failure from standby takeover, while a long multi-round
            // drain still reports progress every round.
            _RecordProgress(duty, context);
            rounds++;
        } while (deletedInRound && rounds < _maxBatchesPerRun);

        return true;
    }

    private static string _OutboxDuty(string outboxName)
    {
        return outboxName.Length <= _ReadableOutboxNameLength
            ? OutboxDutyPrefix + outboxName
            : OutboxDutyPrefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(outboxName)));
    }

    private IClusterDuty _GetDuty(string name, bool primary, CancellationToken stoppingToken)
    {
        IClusterDuty? orphaned = null;
        try
        {
            lock (_dutyGate)
            {
                Ensure.NotDisposed(_disposed, this);
                stoppingToken.ThrowIfCancellationRequested();

                if (_duties.TryGetValue(name, out var duty))
                {
                    return duty;
                }

                duty = _ElectionFor(primary).Declare(name, _waitingInterval);
                if (stoppingToken.IsCancellationRequested || _disposed)
                {
                    orphaned = duty;
                    stoppingToken.ThrowIfCancellationRequested();
                    Ensure.NotDisposed(_disposed, this);
                }

                _duties.Add(name, duty);

                return duty;
            }
        }
        finally
        {
            orphaned?.Dispose();
        }
    }

    // Registers once per server run so shutdown during InfiniteRetryProcessor backoff or between passes withdraws
    // duties even when ProcessAsync is never re-entered.
    private void _EnsureStopHook(CancellationToken stoppingToken)
    {
        if (!stoppingToken.CanBeCanceled)
        {
            return;
        }

        lock (_dutyGate)
        {
            if (_disposed || _stopToken == stoppingToken)
            {
                return;
            }
        }

        var registration = stoppingToken.Register(static state => ((CollectorProcessor)state!)._WithdrawDuties(), this);

        CancellationTokenRegistration toDispose;
        lock (_dutyGate)
        {
            if (_disposed || _stopToken == stoppingToken)
            {
                toDispose = registration;
            }
            else
            {
                toDispose = _stopRegistration;
                _stopToken = stoppingToken;
                _stopRegistration = registration;
            }
        }

        toDispose.Dispose();
    }

    // Without coordination every host cleans every store, as before. A process-local primary storage is cleaned only
    // by the process that owns it, so it never joins the cluster election. Additional outboxes are always shared
    // databases.
    private IClusterDutyElection _ElectionFor(bool primary)
    {
        var processLocal =
            primary
            && _serviceProvider.GetService<IMessagingCapabilityModel>()?.StorageInboxGuarantee
                == InboxGuarantee.ProcessLocal;

        return processLocal
            ? new LocalClusterDutyElection()
            : _serviceProvider.GetService<IClusterDutyElection>() ?? new LocalClusterDutyElection();
    }

    private bool _ShouldRun(IClusterDuty duty, ProcessingContext context)
    {
        try
        {
            return duty.ShouldRun();
        }
        catch (ObjectDisposedException) when (context.IsStopping || _IsDisposed())
        {
            context.ThrowIfStopping();
            return false;
        }
    }

    private void _RecordProgress(IClusterDuty duty, ProcessingContext context)
    {
        try
        {
            duty.RecordProgress();
        }
        catch (ObjectDisposedException) when (context.IsStopping || _IsDisposed())
        {
            context.ThrowIfStopping();
        }
    }

    private bool _IsDisposed()
    {
        lock (_dutyGate)
        {
            return _disposed;
        }
    }

    private void _WithdrawDuties()
    {
        IClusterDuty[] duties;
        lock (_dutyGate)
        {
            if (_duties.Count == 0)
            {
                return;
            }

            duties = [.. _duties.Values];
            _duties.Clear();
        }

        foreach (var duty in duties)
        {
            duty.Dispose();
        }
    }

    // Additional outboxes hold only published rows, so only their expired published rows are swept. Each runs
    // before the primary sweep and absorbs its own failure: one unreachable database must not stop the cleanup of
    // the primary storage or of the other outboxes.
    private async Task<bool> _CollectAdditionalOutboxesAsync(ProcessingContext context)
    {
        var secondaries = _serviceProvider.GetService<MessagingOutboxes>()?.Secondaries ?? [];
        var cleanedAny = false;

        foreach (var outbox in secondaries)
        {
            if (!outbox.IsInitialized)
            {
                continue;
            }

            var category = $"{nameof(CleanupCategory.Published)} ({outbox.Name})";
            try
            {
                var duty = _GetDuty(_OutboxDuty(outbox.Name), primary: false, context.CancellationToken);

                if (!_ShouldRun(duty, context))
                {
                    continue;
                }

                cleanedAny = true;

                var table = outbox.Initializer.GetPublishedTableName();
                var time = _timeProvider.GetUtcNow();
                var rounds = 0;
                int deletedCount;
                do
                {
                    context.ThrowIfStopping();
                    _logger.CollectingExpiredData(category);
                    deletedCount = await outbox
                        .Storage.DeleteExpiresAsync(table, time, _ItemBatch, context.CancellationToken)
                        .ConfigureAwait(false);
                    _RecordProgress(duty, context);
                    rounds++;

                    if (deletedCount != 0)
                    {
                        _metrics.RecordRetentionDeleted(MessagingMetrics.RetentionCategoryPublished, deletedCount);
                        _logger.ExpiredItemsDeleted(deletedCount, category);
                        await context.WaitAsync(_delay).ConfigureAwait(false);
                    }
                } while (deletedCount != 0 && rounds < _maxBatchesPerRun);
            }
            catch (Exception ex) when (!RetryHelper.IsCancellation(ex, context.CancellationToken))
            {
                _logger.ExpiredDataDeleteFailed(ex, category, ex.Message);
            }
        }

        return cleanedAny;
    }

    private static string _CategoryTag(CleanupCategory category) =>
        category switch
        {
            CleanupCategory.Published => MessagingMetrics.RetentionCategoryPublished,
            CleanupCategory.Received => MessagingMetrics.RetentionCategoryReceived,
            CleanupCategory.InboxAudits => MessagingMetrics.RetentionCategoryInboxAudits,
            CleanupCategory.InboxReceipts => MessagingMetrics.RetentionCategoryInboxReceipts,
            _ => throw new UnreachableException(),
        };

    private enum CleanupCategory
    {
        Published,
        Received,
        InboxAudits,
        InboxReceipts,
    }
}

internal static partial class CollectorProcessorLog
{
    [LoggerMessage(
        EventId = 3104,
        Level = LogLevel.Debug,
        Message = "Collecting expired data for category {Category}."
    )]
    internal static partial void CollectingExpiredData(this ILogger logger, string category);

    [LoggerMessage(
        EventId = 3105,
        Level = LogLevel.Debug,
        Message = "Successfully deleted {DeletedCount} expired items for category {Category}."
    )]
    internal static partial void ExpiredItemsDeleted(this ILogger logger, int deletedCount, string category);

    [LoggerMessage(
        EventId = 3106,
        Level = LogLevel.Error,
        Message = "An error occurred while deleting expired data for category {Category}: {ExMessage}"
    )]
    internal static partial void ExpiredDataDeleteFailed(
        this ILogger logger,
        Exception ex,
        string category,
        string exMessage
    );
}
