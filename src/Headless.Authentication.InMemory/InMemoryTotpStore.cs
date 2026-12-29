// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Checks;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

/// <summary>
/// In-memory <see cref="ITotpStore" /> for development and testing, with the atomic semantics of
/// <c>RelationalTotpStore</c>. Never silently evicts confirmed authenticators.
/// </summary>
/// <remarks>
/// Every write holds its subject's lock, and a write inside a unit of work holds it until the unit ends, as a database
/// row lock would. Two open units therefore cannot both use one code: the second waits, then finds it used.
/// </remarks>
internal sealed class InMemoryTotpStore(
    TimeProvider timeProvider,
    IOptionsMonitor<InMemoryAuthenticationOptions> optionsMonitor
) : IEnlistableTotpStore, IDisposable
{
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly IOptionsMonitor<InMemoryAuthenticationOptions> _optionsMonitor = Argument.IsNotNull(
        optionsMonitor
    );
    private readonly InMemoryRowTable<string, Row> _table = new(static subjectId => subjectId);

    // Makes "count, evict, insert" one step, so concurrent new subjects cannot exceed the capacity together.
    private readonly Lock _insertGate = new();

    public Task<TotpAuthenticatorStoreRecord?> GetAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_table.Read(subjectId)?.ToRecord(_timeProvider.GetUtcNow()));
    }

    public async Task<TotpPendingUpsertResult> BeginOrReusePendingAsync(
        TotpStorePendingRequest request,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        Argument.IsPositive(setupLifetime);

        using var held = await _table.LockAsync(request.SubjectId, cancellationToken).ConfigureAwait(false);
        var now = _timeProvider.GetUtcNow();
        var existing = _table.Read(request.SubjectId);

        if (existing is { ConfirmedAt: not null })
        {
            return new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.AlreadyConfirmed };
        }

        if (
            existing is not null
            && request.SetupSessionId is { } sessionId
            && existing.SetupSessionId == sessionId
            && string.Equals(existing.TenantId, request.TenantId, StringComparison.Ordinal)
            && existing.SetupAt + setupLifetime > now
        )
        {
            return new TotpPendingUpsertResult
            {
                Status = TotpPendingUpsertStatus.Reused,
                Record = existing.ToRecord(now),
            };
        }

        var created = new Row
        {
            SubjectId = request.SubjectId,
            TenantId = request.TenantId,
            EnrollmentId = request.EnrollmentId,
            EncryptedSecret = request.EncryptedSecret.ToArray(),
            SetupAt = now,
            SetupSessionId = request.SetupSessionId,
        };

        lock (_insertGate)
        {
            if (existing is null)
            {
                _MakeRoomForNewPending();
            }

            _table.Write(request.SubjectId, created);
        }

        return new TotpPendingUpsertResult { Status = TotpPendingUpsertStatus.Created, Record = created.ToRecord(now) };
    }

    public Task<DateTimeOffset?> TryConfirmAsync(
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        return _WriteAsync(
            subjectId,
            _Confirm(enrollmentId, matchedStep, recoveryCodeHashes, setupLifetime),
            cancellationToken
        );
    }

    public Task<bool> TryAdvanceStepAsync(
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        return _WriteAsync(subjectId, _AdvanceStep(enrollmentId, step), cancellationToken);
    }

    public Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeAsync(
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        return _WriteAsync(subjectId, _ConsumeRecoveryCode(codeHash), cancellationToken);
    }

    public Task<bool> ReplaceRecoveryCodesAsync(
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        return _WriteAsync(subjectId, _ReplaceRecoveryCodes(codeHashes), cancellationToken);
    }

    public Task<int> CountRecoveryCodesAsync(string subjectId, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_table.Read(subjectId)?.RecoveryCodeHashes.Count ?? 0);
    }

    public Task<bool> DisableAsync(string subjectId, CancellationToken cancellationToken)
    {
        return _WriteAsync(subjectId, _Disable, cancellationToken);
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        InMemoryEnlistment.Validate(unitOfWork, "ITotpService");
    }

    public async Task<TotpAuthenticatorStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);
        cancellationToken.ThrowIfCancellationRequested();
        var transaction = _table.Join(unitOfWork);
        var row = await _LockExistingAsync(transaction, subjectId, cancellationToken).ConfigureAwait(false);

        return row?.ToRecord(transaction.Now(_timeProvider));
    }

    public Task<DateTimeOffset?> TryConfirmEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime,
        CancellationToken cancellationToken
    )
    {
        return _StageAsync(
            unitOfWork,
            subjectId,
            _Confirm(enrollmentId, matchedStep, recoveryCodeHashes, setupLifetime),
            cancellationToken
        );
    }

    public Task<bool> TryAdvanceStepEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        Guid enrollmentId,
        long step,
        CancellationToken cancellationToken
    )
    {
        return _StageAsync(unitOfWork, subjectId, _AdvanceStep(enrollmentId, step), cancellationToken);
    }

    public Task<TotpRecoveryCodeConsumeResult?> TryConsumeRecoveryCodeEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        ReadOnlyMemory<byte> codeHash,
        CancellationToken cancellationToken
    )
    {
        return _StageAsync(unitOfWork, subjectId, _ConsumeRecoveryCode(codeHash), cancellationToken);
    }

    public Task<bool> ReplaceRecoveryCodesEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        IReadOnlyList<ReadOnlyMemory<byte>> codeHashes,
        CancellationToken cancellationToken
    )
    {
        return _StageAsync(unitOfWork, subjectId, _ReplaceRecoveryCodes(codeHashes), cancellationToken);
    }

    public Task<bool> DisableEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        CancellationToken cancellationToken
    )
    {
        return _StageAsync(unitOfWork, subjectId, _Disable, cancellationToken);
    }

    public void Dispose()
    {
        _table.Dispose();
    }

    private async Task<T> _WriteAsync<T>(string subjectId, Change<T> change, CancellationToken cancellationToken)
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        using var held = await _table.LockAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var current = _table.Read(subjectId);
        var (result, next) = change(current, _timeProvider.GetUtcNow());

        if (!ReferenceEquals(next, current))
        {
            _table.Write(subjectId, next);
        }

        return result;
    }

    private async Task<T> _StageAsync<T>(
        IUnitOfWork unitOfWork,
        string subjectId,
        Change<T> change,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrWhiteSpace(subjectId);

        var transaction = _table.Join(unitOfWork);
        var current = await _LockExistingAsync(transaction, subjectId, cancellationToken).ConfigureAwait(false);
        var (result, next) = change(current, transaction.Now(_timeProvider));

        if (!ReferenceEquals(next, current))
        {
            transaction.Stage(subjectId, next);
        }

        return result;
    }

    // As the relational stores do: an existing row stays locked until the unit ends, whether or not the unit changes it,
    // and a subject without one is not locked. No change creates a row, so an absent subject never needs its lock.
    private static async ValueTask<Row?> _LockExistingAsync(
        UnitRowTransaction<string, Row> transaction,
        string subjectId,
        CancellationToken cancellationToken
    )
    {
        await transaction.LockAsync(subjectId, cancellationToken).ConfigureAwait(false);
        var row = transaction.Read(subjectId);

        if (row is null)
        {
            transaction.Unlock(subjectId);
        }

        return row;
    }

    private static Change<DateTimeOffset?> _Confirm(
        Guid enrollmentId,
        long matchedStep,
        IReadOnlyList<ReadOnlyMemory<byte>> recoveryCodeHashes,
        TimeSpan setupLifetime
    )
    {
        Argument.IsNotEmpty(enrollmentId);
        Argument.IsNotNull(recoveryCodeHashes);
        Argument.IsPositive(setupLifetime);

        return (row, now) =>
            row is { ConfirmedAt: null } && row.EnrollmentId == enrollmentId && row.SetupAt + setupLifetime > now
                ? (
                    now,
                    row with
                    {
                        ConfirmedAt = now,
                        SetupSessionId = null,
                        LastUsedStep = matchedStep,
                        RecoveryCodeHashes = _ToHexSet(recoveryCodeHashes),
                    }
                )
                : (null, row);
    }

    private static Change<bool> _AdvanceStep(Guid enrollmentId, long step)
    {
        Argument.IsNotEmpty(enrollmentId);

        return (row, _) =>
            row is { ConfirmedAt: not null }
            && row.EnrollmentId == enrollmentId
            && (row.LastUsedStep is not { } lastUsed || lastUsed < step)
                ? (true, row with { LastUsedStep = step })
                : (false, row);
    }

    private static Change<TotpRecoveryCodeConsumeResult?> _ConsumeRecoveryCode(ReadOnlyMemory<byte> codeHash)
    {
        var hex = Convert.ToHexStringLower(codeHash.Span);

        return (row, _) =>
            row is { ConfirmedAt: not null } && row.RecoveryCodeHashes.Contains(hex)
                ? (
                    new TotpRecoveryCodeConsumeResult
                    {
                        SubjectId = row.SubjectId,
                        TenantId = row.TenantId,
                        EnrollmentId = row.EnrollmentId,
                    },
                    row with
                    {
                        RecoveryCodeHashes = row.RecoveryCodeHashes.Remove(hex),
                    }
                )
                : (null, row);
    }

    private static Change<bool> _ReplaceRecoveryCodes(IReadOnlyList<ReadOnlyMemory<byte>> codeHashes)
    {
        Argument.IsNotNull(codeHashes);

        return (row, _) =>
            row is { ConfirmedAt: not null }
                ? (true, row with { RecoveryCodeHashes = _ToHexSet(codeHashes) })
                : (false, row);
    }

    private static (bool Result, Row? Next) _Disable(Row? row, DateTimeOffset now) => (row is not null, null);

    private static ImmutableHashSet<string> _ToHexSet(IReadOnlyList<ReadOnlyMemory<byte>> hashes) =>
        hashes.Select(static hash => Convert.ToHexStringLower(hash.Span)).ToImmutableHashSet(StringComparer.Ordinal);

    private void _MakeRoomForNewPending()
    {
        var max = _optionsMonitor.CurrentValue.MaxAuthenticators;

        if (_table.Rows.Count < max)
        {
            return;
        }

        // Only evict unconfirmed pending setups; never silently disable confirmed MFA enrollments. A pending setup whose
        // lock is taken is being confirmed or replaced, so it stays too.
        foreach (
            var candidate in _table.Rows.Values.Where(static x => x.ConfirmedAt is null).OrderBy(static x => x.SetupAt)
        )
        {
            if (_table.TryLock(candidate.SubjectId) is not { } releaser)
            {
                continue;
            }

            using (releaser)
            {
                if (_table.Read(candidate.SubjectId) is { ConfirmedAt: null })
                {
                    _table.Write(candidate.SubjectId, row: null);
                    return;
                }
            }
        }

        throw new InvalidOperationException(
            string.Create(
                CultureInfo.InvariantCulture,
                $"In-memory TOTP store capacity ({max}) is full with confirmed authenticators. Increase InMemoryAuthenticationOptions.MaxAuthenticators."
            )
        );
    }

    /// <summary>
    /// Decides one write from the current row: returns the call's result and the row's next value, which is the same
    /// instance when nothing changes and <see langword="null" /> when the row goes.
    /// </summary>
    private delegate (T Result, Row? Next) Change<T>(Row? row, DateTimeOffset now);

    private sealed record Row
    {
        public required string SubjectId { get; init; }
        public string? TenantId { get; init; }
        public required Guid EnrollmentId { get; init; }
        public required byte[] EncryptedSecret { get; init; }
        public required DateTimeOffset SetupAt { get; init; }
        public DateTimeOffset? ConfirmedAt { get; init; }
        public Guid? SetupSessionId { get; init; }
        public long? LastUsedStep { get; init; }
        public ImmutableHashSet<string> RecoveryCodeHashes { get; init; } = [];

        public TotpAuthenticatorStoreRecord ToRecord(DateTimeOffset storeNow) =>
            new()
            {
                SubjectId = SubjectId,
                TenantId = TenantId,
                EnrollmentId = EnrollmentId,
                EncryptedSecret = (byte[])EncryptedSecret.Clone(),
                SetupAt = SetupAt,
                ConfirmedAt = ConfirmedAt,
                SetupSessionId = SetupSessionId,
                LastUsedStep = LastUsedStep,
                StoreNow = storeNow,
            };
    }
}
