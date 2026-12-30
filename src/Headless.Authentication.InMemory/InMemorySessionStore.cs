// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.Runtime.InteropServices;
using Headless.Authentication.Internal;
using Headless.Checks;
using Headless.UnitOfWork;
using Headless.UnitOfWork.Internal;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

internal sealed class InMemorySessionStore : IEnlistableSessionStore, IDisposable
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, SessionStoreRecord> _sessions = [];
    private readonly CommittedRows<SessionStoreRecord> _committed;

    // Holds no rows, only one lock per session: every rotation takes it, and a unit keeps it until the unit ends, so two
    // open units can never both rotate one refresh token.
    private readonly InMemoryRowTable<Guid, SessionStoreRecord> _rotations = new(static id => id.ToString("N"));
    private readonly TimeProvider _timeProvider;
    private readonly InMemoryAuthenticationOptions _options;

    public InMemorySessionStore(TimeProvider timeProvider, IOptions<InMemoryAuthenticationOptions> optionsAccessor)
    {
        _timeProvider = Argument.IsNotNull(timeProvider);
        _options = Argument.IsNotNull(optionsAccessor).Value;
        _committed = new(_sessions, () => _EvictIfAtCapacityLocked(_timeProvider.GetUtcNow()));
    }

    public Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_CreateLocked(_committed, request));
        }
    }

    public Task<SessionStoreRecord?> GetAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_sessions.GetValueOrDefault(sessionId));
        }
    }

    public Task<SessionRecord?> GetActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            return Task.FromResult(
                _IsChainActiveLocked(_committed, sessionId, now) && _sessions.TryGetValue(sessionId, out var stored)
                    ? stored.Session
                    : null
            );
        }
    }

    public async Task<SessionStoreRotateResult> RotateAsync(
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        PortableField.Optional(request.ActiveKeyId, SessionFieldLimits.KeyIdMaxLength, nameof(request.ActiveKeyId));
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            // Generations only grow, so an older token under the Conflict policy can revoke the session but never rotate
            // it. Like RevokeAsync it does not wait for the rotation lock, which a failed unit still holds while its
            // OnFailed callbacks revoke a replayed session.
            if (
                request.GracePolicy == SessionGracePolicy.Conflict
                && _committed.Find(request.SessionId) is { } stored
                && request.PresentedGeneration < stored.Session.Generation
            )
            {
                return _RotateLocked(_committed, request);
            }
        }

        using var rotation = await _rotations.LockAsync(request.SessionId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            return _RotateLocked(_committed, request);
        }
    }

    public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_IsChainActiveLocked(_committed, sessionId, _timeProvider.GetUtcNow()));
        }
    }

    public Task<IReadOnlySet<Guid>> GetActiveIdsAsync(
        IReadOnlyCollection<Guid> sessionIds,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(sessionIds);
        cancellationToken.ThrowIfCancellationRequested();

        if (sessionIds.Count == 0)
        {
            return Task.FromResult<IReadOnlySet<Guid>>(FrozenSet<Guid>.Empty);
        }

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var active = new HashSet<Guid>();

            foreach (var sessionId in sessionIds)
            {
                if (
                    sessionId != Guid.Empty
                    && !active.Contains(sessionId)
                    && _IsChainActiveLocked(_committed, sessionId, now)
                )
                {
                    active.Add(sessionId);
                }
            }

            return Task.FromResult<IReadOnlySet<Guid>>(active);
        }
    }

    public Task<SessionRecord?> RecordFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(proofs);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_UpdateFactorProofsLocked(_committed, sessionId, proofs, replace: false));
        }
    }

    public Task<SessionRecord?> ReplaceFactorProofsAsync(
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(proofs);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_UpdateFactorProofsLocked(_committed, sessionId, proofs, replace: true));
        }
    }

    public Task<SessionRecord?> UpdateScopeAsync(SessionStoreScopeUpdate update, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(update);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_UpdateScopeLocked(_committed, update));
        }
    }

    public Task<bool> RevokeAsync(
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var (revoked, _) = _RevokeWithDescendantsLocked(
                _committed,
                sessionId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                _timeProvider.GetUtcNow(),
                filterReturnedToActive: false
            );
            return Task.FromResult(revoked.Count > 0);
        }
    }

    public Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var (liveRevoked, _) = _RevokeAllLocked(
                _committed,
                subjectId,
                tenantId,
                accountId,
                reason,
                revocationDetail,
                revokedBySubjectId,
                exceptSessionId
            );
            return Task.FromResult<IReadOnlyList<SessionRecord>>(liveRevoked);
        }
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
        string? accountId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var list = new List<SessionRecord>();

            foreach (var stored in _sessions.Values)
            {
                var s = stored.Session;

                if (!string.Equals(s.SubjectId, subjectId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (tenantId is not null && !string.Equals(s.TenantId, tenantId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (accountId is not null && !string.Equals(s.AccountId, accountId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (_IsChainActiveLocked(_committed, s.SessionId, now))
                {
                    list.Add(s);
                }
            }

            list.Sort(static (a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            return Task.FromResult<IReadOnlyList<SessionRecord>>(list);
        }
    }

    public Task<SessionPage> ListForSubjectAsync(SessionListQuery query, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(query);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var list = new List<SessionRecord>();

            foreach (var stored in _sessions.Values)
            {
                var s = stored.Session;

                if (!string.Equals(s.SubjectId, query.SubjectId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (query.TenantId is not null && !string.Equals(s.TenantId, query.TenantId, StringComparison.Ordinal))
                {
                    continue;
                }

                if (
                    query.AccountId is not null
                    && !string.Equals(s.AccountId, query.AccountId, StringComparison.Ordinal)
                )
                {
                    continue;
                }

                if (!query.IncludeEnded && !_IsChainActiveLocked(_committed, s.SessionId, now))
                {
                    continue;
                }

                list.Add(s);
            }

            list.Sort(static (a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            var total = list.Count;
            var items = query.Offset >= total ? [] : list.Skip(query.Offset).Take(query.Limit).ToArray();

            return Task.FromResult(new SessionPage { Items = items, TotalCount = total });
        }
    }

    public Task<int> PurgeExpiredAsync(TimeSpan retention, int batchSize, CancellationToken cancellationToken)
    {
        Argument.IsPositive(batchSize);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var cutoff = now - retention;
            var toRemove = new List<Guid>();

            foreach (var (id, stored) in _sessions)
            {
                var s = stored.Session;

                if (
                    (s.RevokedAt is null && (s.AbsoluteExpiresAt <= cutoff || s.IdleExpiresAt <= cutoff))
                    || (s.RevokedAt is { } revokedAt && revokedAt <= cutoff)
                )
                {
                    toRemove.Add(id);

                    if (toRemove.Count >= batchSize)
                    {
                        break;
                    }
                }
            }

            foreach (var id in toRemove)
            {
                _sessions.Remove(id);
            }

            return Task.FromResult(toRemove.Count);
        }
    }

    public void ValidateEnlistment(IUnitOfWork unitOfWork)
    {
        InMemoryEnlistment.Validate(unitOfWork, nameof(ISessionManager));
    }

    public Task<SessionStoreRecord> CreateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreCreateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);

        return _RunEnlisted(unitOfWork, rows => _CreateLocked(rows, request), cancellationToken);
    }

    public Task<SessionStoreRecord?> GetEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted(unitOfWork, rows => rows.Find(sessionId), cancellationToken, sessionId);
    }

    public Task<bool> IsWithinGraceWindowEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        TimeSpan graceWindow,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted(
            unitOfWork,
            rows =>
                graceWindow > TimeSpan.Zero
                && rows.Find(sessionId)?.Session.RotatedAt is { } rotatedAt
                && rotatedAt + graceWindow >= _timeProvider.GetUtcNow(),
            cancellationToken,
            sessionId
        );
    }

    public async Task<SessionStoreRotateResult> RotateEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        PortableField.Optional(request.ActiveKeyId, SessionFieldLimits.KeyIdMaxLength, nameof(request.ActiveKeyId));

        // Joined before the lock, so the unit's commit writes the rotation before it releases the session.
        var staged = StagedRows<SessionStoreRecord>.Join(unitOfWork, _committed, _gate);
        await _rotations.Join(unitOfWork).LockAsync(request.SessionId, cancellationToken).ConfigureAwait(false);

        lock (_gate)
        {
            // Another rotation may have committed while this one waited, under a write this unit staged earlier.
            staged.Rebase(request.SessionId);

            return _RotateLocked(staged, request);
        }
    }

    public Task<SessionRecord?> RecordFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        string? requiredRealm,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNullOrEmpty(proofs);

        return _RunEnlisted(
            unitOfWork,
            rows =>
                string.Equals(rows.Find(sessionId)?.Session.Realm, requiredRealm, StringComparison.Ordinal)
                    ? _UpdateFactorProofsLocked(rows, sessionId, proofs, replace: false)
                    : null,
            cancellationToken,
            sessionId
        );
    }

    public Task<SessionRecord?> ReplaceFactorProofsEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(proofs);

        return _RunEnlisted(
            unitOfWork,
            rows => _UpdateFactorProofsLocked(rows, sessionId, proofs, replace: true),
            cancellationToken,
            sessionId
        );
    }

    public Task<SessionRecord?> UpdateScopeEnlistedAsync(
        IUnitOfWork unitOfWork,
        SessionStoreScopeUpdate update,
        string? requiredRealm,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(update);

        return _RunEnlisted(
            unitOfWork,
            rows =>
                string.Equals(rows.Find(update.SessionId)?.Session.Realm, requiredRealm, StringComparison.Ordinal)
                    ? _UpdateScopeLocked(rows, update)
                    : null,
            cancellationToken,
            update.SessionId
        );
    }

    public Task<bool> RevokeEnlistedAsync(
        IUnitOfWork unitOfWork,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted(
            unitOfWork,
            rows =>
                _RevokeWithDescendantsLocked(
                    rows,
                    sessionId,
                    reason,
                    revocationDetail,
                    revokedBySubjectId,
                    _timeProvider.GetUtcNow(),
                    filterReturnedToActive: false
                ).Revoked.Count > 0,
            cancellationToken
        );
    }

    public Task<IReadOnlyList<SessionRecord>> RevokeAllForSubjectEnlistedAsync(
        IUnitOfWork unitOfWork,
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        return _RunEnlisted<IReadOnlyList<SessionRecord>>(
            unitOfWork,
            rows =>
            {
                var (liveRevoked, anyWritten) = _RevokeAllLocked(
                    rows,
                    subjectId,
                    tenantId,
                    accountId,
                    reason,
                    revocationDetail,
                    revokedBySubjectId,
                    exceptSessionId
                );

                if (anyWritten)
                {
                    Headless.Authentication.Internal.UnitOfWorkEnlistment.PreventUnsafeReplay(unitOfWork);
                }

                return liveRevoked;
            },
            cancellationToken
        );
    }

    public void Dispose()
    {
        _rotations.Dispose();
    }

    private Task<T> _RunEnlisted<T>(
        IUnitOfWork unitOfWork,
        Func<IRowView<SessionStoreRecord>, T> operation,
        CancellationToken cancellationToken,
        Guid? refreshedSessionId = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staged = StagedRows<SessionStoreRecord>.Join(unitOfWork, _committed, _gate);

        lock (_gate)
        {
            if (refreshedSessionId is { } sessionId)
            {
                // A session this unit already changed may have been rotated or revoked since, which a stale copy hides.
                staged.Rebase(sessionId);
            }

            return Task.FromResult(operation(staged));
        }
    }

    private SessionStoreRotateResult _RotateLocked(IRowView<SessionStoreRecord> rows, SessionStoreRotateRequest request)
    {
        var now = _timeProvider.GetUtcNow();

        if (rows.Find(request.SessionId) is not { } stored)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.NotFound,
            };
        }

        var session = stored.Session;

        if (session.IsRevoked)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.Revoked,
                Record = stored,
            };
        }

        if (!session.AllowRefresh)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.RefreshNotAllowed,
                Record = stored,
            };
        }

        if (
            session.Impersonation is { } impersonation
            && !_IsChainActiveLocked(rows, impersonation.ImpersonatorSessionId, now)
        )
        {
            _RevokeWithDescendantsLocked(
                rows,
                session.SessionId,
                SessionRevocationReason.ParentSessionRevoked,
                revocationDetail: null,
                revokedBySubjectId: null,
                now
            );

            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.ParentSessionInactive,
                Record = rows.Find(session.SessionId),
            };
        }

        if (session.AbsoluteExpiresAt <= now)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.AbsoluteExpired,
                Record = stored,
            };
        }

        if (session.IdleExpiresAt <= now)
        {
            return new SessionStoreRotateResult
            {
                Succeeded = false,
                FailureReason = SessionRefreshFailureReason.IdleExpired,
                Record = stored,
            };
        }

        var scopeChanged = request.ExpectedScope?.Matches(session) == false;

        if (request.PresentedGeneration == session.Generation)
        {
            if (scopeChanged)
            {
                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                    Record = stored,
                };
            }

            var nextIdle = now + request.IdleLifetime;

            if (nextIdle > session.AbsoluteExpiresAt)
            {
                nextIdle = session.AbsoluteExpiresAt;
            }

            rows.Write(
                session.SessionId,
                // A unit applies this at commit. It holds the session's rotation lock, so the generation is still this
                // one, but the session may have been revoked or purged since.
                current =>
                    current is { Session.IsRevoked: false }
                        ? current with
                        {
                            KeyId = request.ActiveKeyId ?? current.KeyId,
                            Session = current.Session with
                            {
                                Generation = session.Generation + 1,
                                RotatedAt = now,
                                IdleExpiresAt = nextIdle,
                                DeviceMetadata = AuthenticationJsonSerializer.MergeDeviceMetadata(
                                    current.Session.DeviceMetadata,
                                    request.DeviceMetadata
                                ),
                                Metadata = AuthenticationJsonSerializer.MergeMetadata(
                                    current.Session.Metadata,
                                    request.MetadataUpdates
                                ),
                            },
                        }
                        : null
            );

            return new SessionStoreRotateResult
            {
                Succeeded = true,
                ReusedWithinGrace = false,
                Record = rows.Find(session.SessionId),
            };
        }

        var withinGrace =
            request.PresentedGeneration == session.Generation - 1
            && request.GraceWindow > TimeSpan.Zero
            && session.RotatedAt is { } rotatedAt
            && rotatedAt + request.GraceWindow >= now;

        if (withinGrace)
        {
            if (scopeChanged || request.GracePolicy == SessionGracePolicy.Conflict)
            {
                return new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                    Record = stored,
                };
            }

            return new SessionStoreRotateResult
            {
                Succeeded = true,
                ReusedWithinGrace = true,
                Record = stored,
            };
        }

        _RevokeWithDescendantsLocked(
            rows,
            session.SessionId,
            SessionRevocationReason.TokenReuse,
            revocationDetail: null,
            revokedBySubjectId: null,
            now
        );

        return new SessionStoreRotateResult
        {
            Succeeded = false,
            FailureReason = SessionRefreshFailureReason.TokenReuseDetected,
            Record = rows.Find(session.SessionId),
        };
    }

    private SessionStoreRecord _CreateLocked(IRowView<SessionStoreRecord> rows, SessionStoreCreateRequest request)
    {
        var now = _timeProvider.GetUtcNow();

        var absoluteExpiresAt = now + request.AbsoluteLifetime;

        if (request.AbsoluteExpiresAtCap is { } cap)
        {
            if (cap <= now)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(request),
                    "AbsoluteExpiresAtCap must be in the future on the store clock."
                );
            }

            if (cap < absoluteExpiresAt)
            {
                absoluteExpiresAt = cap;
            }
        }

        var idleExpiresAt = now + request.IdleLifetime;

        if (idleExpiresAt > absoluteExpiresAt)
        {
            idleExpiresAt = absoluteExpiresAt;
        }

        var session = new SessionRecord
        {
            SessionId = request.SessionId,
            TenantId = request.TenantId,
            Realm = request.Realm,
            SubjectId = request.SubjectId,
            AccountId = request.AccountId,
            AccountType = request.AccountType,
            LifetimeClass = request.LifetimeClass,
            AllowRefresh = request.AllowRefresh,
            Generation = 1,
            CreatedAt = now,
            RotatedAt = null,
            IdleExpiresAt = idleExpiresAt,
            AbsoluteExpiresAt = absoluteExpiresAt,
            RevokedAt = null,
            RevocationReason = null,
            RevocationDetail = null,
            RevokedBySubjectId = null,
            FactorProofs = [.. request.FactorProofs],
            Impersonation = request.Impersonation,
            DeviceMetadata = request.DeviceMetadata,
            Metadata = request.Metadata is null
                ? null
                : new Dictionary<string, string>(request.Metadata, StringComparer.Ordinal),
        };

        var stored = new SessionStoreRecord
        {
            Session = session,
            SessionSalt = request.SessionSalt.ToArray(),
            KeyId = request.KeyId,
        };

        rows.Write(request.SessionId, _ => stored);

        return stored;
    }

    private SessionRecord? _UpdateFactorProofsLocked(
        IRowView<SessionStoreRecord> rows,
        Guid sessionId,
        IReadOnlyList<AuthenticationMethodProof> proofs,
        bool replace
    )
    {
        if (
            rows.Find(sessionId) is not { } stored
            || !_IsChainActiveLocked(rows, stored.Session.SessionId, _timeProvider.GetUtcNow())
        )
        {
            return null;
        }

        rows.Write(
            sessionId,
            // A unit applies this at commit, when the session may have rotated, ended, or been purged since.
            current =>
                current is { Session.IsRevoked: false }
                    ? current with
                    {
                        Session = current.Session with
                        {
                            FactorProofs = replace
                                ? [.. proofs]
                                : AuthenticationJsonSerializer.MergeFactorProofs(current.Session.FactorProofs, proofs),
                        },
                    }
                    : null
        );

        return rows.Find(sessionId)?.Session;
    }

    private SessionRecord? _UpdateScopeLocked(IRowView<SessionStoreRecord> rows, SessionStoreScopeUpdate update)
    {
        var now = _timeProvider.GetUtcNow();

        if (rows.Find(update.SessionId) is not { } stored || !_IsChainActiveLocked(rows, stored.Session.SessionId, now))
        {
            return null;
        }

        rows.Write(
            update.SessionId,
            // A unit applies this at commit, when the session may have rotated, ended, or been purged since.
            current =>
                current is { Session.IsRevoked: false }
                    ? current with
                    {
                        Session = _ApplyScope(current.Session, update),
                    }
                    : null
        );

        return rows.Find(update.SessionId)?.Session;
    }

    private static SessionRecord _ApplyScope(SessionRecord session, SessionStoreScopeUpdate update)
    {
        return session with
        {
            TenantId = update.UpdateTenantId ? update.TenantId : session.TenantId,
            AccountId = update.UpdateAccountId ? update.AccountId : session.AccountId,
            AccountType = update.UpdateAccountType ? update.AccountType : session.AccountType,
            Metadata = AuthenticationJsonSerializer.MergeMetadata(
                session.Metadata,
                update.MetadataUpdates,
                update.MetadataKeysToRemove
            ),
        };
    }

    private (List<SessionRecord> LiveRevoked, bool AnyWritten) _RevokeAllLocked(
        IRowView<SessionStoreRecord> rows,
        string subjectId,
        string? tenantId,
        string? accountId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        Guid? exceptSessionId
    )
    {
        var now = _timeProvider.GetUtcNow();
        var matching = new List<Guid>();

        foreach (var stored in rows.Rows)
        {
            var s = stored.Session;

            if (s.IsRevoked)
            {
                continue;
            }

            if (!string.Equals(s.SubjectId, subjectId, StringComparison.Ordinal))
            {
                continue;
            }

            if (tenantId is not null && !string.Equals(s.TenantId, tenantId, StringComparison.Ordinal))
            {
                continue;
            }

            if (accountId is not null && !string.Equals(s.AccountId, accountId, StringComparison.Ordinal))
            {
                continue;
            }

            if (exceptSessionId is { } except && s.SessionId == except)
            {
                continue;
            }

            matching.Add(s.SessionId);
        }

        // Revoke every unrevoked match (even if its idle deadline passed) so an outside revoke still wins over a
        // unit's uncommitted rotation, then return only sessions that were active on the store clock.
        return _RevokeWithDescendantsLocked(
            rows,
            CollectionsMarshal.AsSpan(matching),
            reason,
            revocationDetail,
            revokedBySubjectId,
            now,
            filterReturnedToActive: true
        );
    }

    private static bool _IsChainActiveLocked(IRowView<SessionStoreRecord> rows, Guid sessionId, DateTimeOffset now)
    {
        var depth = 0;
        var currentId = sessionId;

        while (depth <= SessionFieldLimits.MaxActorChainDepth)
        {
            if (rows.Find(currentId) is not { } stored || !_IsSingleRowActiveLocked(stored.Session, now))
            {
                return false;
            }

            if (stored.Session.Impersonation is not { } impersonation)
            {
                return true;
            }

            currentId = impersonation.ImpersonatorSessionId;
            depth++;
        }

        return false;
    }

    private static bool _IsSingleRowActiveLocked(SessionRecord session, DateTimeOffset now)
    {
        return !session.IsRevoked && session.IdleExpiresAt > now && session.AbsoluteExpiresAt > now;
    }

    private static (List<SessionRecord> Revoked, bool AnyWritten) _RevokeWithDescendantsLocked(
        IRowView<SessionStoreRecord> rows,
        Guid rootSessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        DateTimeOffset now,
        bool filterReturnedToActive = false
    ) =>
        _RevokeWithDescendantsLocked(
            rows,
            [rootSessionId],
            reason,
            revocationDetail,
            revokedBySubjectId,
            now,
            filterReturnedToActive
        );

    private static (List<SessionRecord> Revoked, bool AnyWritten) _RevokeWithDescendantsLocked(
        IRowView<SessionStoreRecord> rows,
        ReadOnlySpan<Guid> rootSessionIds,
        SessionRevocationReason reason,
        string? revocationDetail,
        string? revokedBySubjectId,
        DateTimeOffset now,
        bool filterReturnedToActive
    )
    {
        HashSet<Guid>? liveIds = null;

        if (filterReturnedToActive)
        {
            liveIds = [];
            var probe = new Queue<(Guid Id, int Depth)>();

            foreach (var rootId in rootSessionIds)
            {
                if (_IsChainActiveLocked(rows, rootId, now) && liveIds.Add(rootId))
                {
                    probe.Enqueue((rootId, 0));
                }
            }

            while (probe.Count > 0)
            {
                var (currentId, depth) = probe.Dequeue();

                if (depth >= SessionFieldLimits.MaxActorChainDepth)
                {
                    continue;
                }

                foreach (var candidate in rows.Rows)
                {
                    if (
                        candidate.Session.Impersonation?.ImpersonatorSessionId == currentId
                        && _IsSingleRowActiveLocked(candidate.Session, now)
                        && liveIds.Add(candidate.Session.SessionId)
                    )
                    {
                        probe.Enqueue((candidate.Session.SessionId, depth + 1));
                    }
                }
            }
        }

        var revoked = new List<SessionRecord>();
        var anyWritten = false;
        var queue = new Queue<(Guid Id, bool IsRoot, int Depth)>();

        // Revoke directly matching roots first so a matching descendant keeps the requested reason and detail
        // instead of being overwritten by ParentSessionRevoked from an ancestor root.
        foreach (var rootId in rootSessionIds)
        {
            if (
                _TryRevokeRowLocked(rows, rootId, reason, revocationDetail, isRoot: true, revokedBySubjectId, now) is
                { } rootRecord
            )
            {
                anyWritten = true;

                if (liveIds is null || liveIds.Contains(rootRecord.SessionId))
                {
                    revoked.Add(rootRecord);
                }
            }

            queue.Enqueue((rootId, IsRoot: true, Depth: 0));
        }

        while (queue.Count > 0)
        {
            var (currentId, isRoot, depth) = queue.Dequeue();

            if (
                !isRoot
                && _TryRevokeRowLocked(
                    rows,
                    currentId,
                    SessionRevocationReason.ParentSessionRevoked,
                    revocationDetail: null,
                    isRoot: false,
                    revokedBySubjectId,
                    now
                )
                    is { } descendantRecord
            )
            {
                anyWritten = true;

                if (liveIds is null || liveIds.Contains(descendantRecord.SessionId))
                {
                    revoked.Add(descendantRecord);
                }
            }

            if (depth >= SessionFieldLimits.MaxActorChainDepth)
            {
                continue;
            }

            foreach (var candidate in rows.Rows)
            {
                if (!candidate.Session.IsRevoked && candidate.Session.Impersonation?.ImpersonatorSessionId == currentId)
                {
                    queue.Enqueue((candidate.Session.SessionId, IsRoot: false, Depth: depth + 1));
                }
            }
        }

        return (revoked, anyWritten);
    }

    private static SessionRecord? _TryRevokeRowLocked(
        IRowView<SessionStoreRecord> rows,
        Guid sessionId,
        SessionRevocationReason reason,
        string? revocationDetail,
        bool isRoot,
        string? revokedBySubjectId,
        DateTimeOffset now
    )
    {
        if (rows.Find(sessionId) is not { Session.IsRevoked: false })
        {
            return null;
        }

        rows.Write(
            sessionId,
            // A unit applies this at commit, when the session may have ended or been purged since.
            current =>
                current is { Session.IsRevoked: false }
                    ? current with
                    {
                        Session = current.Session with
                        {
                            RevokedAt = now,
                            RevocationReason = reason,
                            RevocationDetail = isRoot ? revocationDetail : current.Session.RevocationDetail,
                            RevokedBySubjectId = revokedBySubjectId ?? current.Session.RevokedBySubjectId,
                        },
                    }
                    : null
        );

        return rows.Find(sessionId)?.Session;
    }

    private void _EvictIfAtCapacityLocked(DateTimeOffset now)
    {
        if (_sessions.Count < _options.MaxSessions)
        {
            return;
        }

        var expired = _sessions
            .Where(kvp => !_IsSingleRowActiveLocked(kvp.Value.Session, now))
            .Select(static kvp => kvp.Key)
            .ToList();

        foreach (var id in expired)
        {
            _sessions.Remove(id);
        }

        if (_sessions.Count >= _options.MaxSessions)
        {
            var oldest = _sessions.OrderBy(static kvp => kvp.Value.Session.CreatedAt).First().Key;
            _sessions.Remove(oldest);
        }
    }
}
