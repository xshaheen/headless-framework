// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Authentication.Internal;
using Headless.Checks;
using Microsoft.Extensions.Options;

namespace Headless.Authentication.InMemory;

internal sealed class InMemorySessionStore(
    TimeProvider timeProvider,
    IOptions<InMemoryAuthenticationOptions> optionsAccessor
) : ISessionStore
{
    private readonly Lock _gate = new();
    private readonly Dictionary<Guid, SessionStoreRecord> _sessions = [];
    private readonly TimeProvider _timeProvider = Argument.IsNotNull(timeProvider);
    private readonly InMemoryAuthenticationOptions _options = Argument.IsNotNull(optionsAccessor).Value;

    public Task<SessionStoreRecord> CreateAsync(SessionStoreCreateRequest request, CancellationToken cancellationToken)
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            _EvictIfAtCapacityLocked(now);

            var session = new SessionRecord
            {
                SessionId = request.SessionId,
                TenantId = request.TenantId,
                SubjectId = request.SubjectId,
                AccountType = request.AccountType,
                LifetimeClass = request.LifetimeClass,
                Generation = 1,
                CreatedAt = now,
                RotatedAt = null,
                IdleExpiresAt = now + request.IdleLifetime,
                AbsoluteExpiresAt = now + request.AbsoluteLifetime,
                RevokedAt = null,
                RevocationReason = null,
                FactorProofs = [.. request.FactorProofs],
                Impersonation = request.Impersonation,
                DeviceMetadata = request.DeviceMetadata,
            };

            var stored = new SessionStoreRecord
            {
                Session = session,
                SessionSalt = request.SessionSalt.ToArray(),
                KeyId = request.KeyId,
            };

            _sessions[request.SessionId] = stored;
            return Task.FromResult(stored);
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

    public Task<SessionStoreRotateResult> RotateAsync(
        SessionStoreRotateRequest request,
        CancellationToken cancellationToken
    )
    {
        Argument.IsNotNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();

            if (!_sessions.TryGetValue(request.SessionId, out var stored))
            {
                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.NotFound,
                    }
                );
            }

            var session = stored.Session;

            if (session.IsRevoked)
            {
                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.Revoked,
                    }
                );
            }

            if (
                session.Impersonation is { } impersonation
                && !_IsChainActiveLocked(impersonation.ImpersonatorSessionId, now)
            )
            {
                _sessions[session.SessionId] = stored with
                {
                    Session = session with
                    {
                        RevokedAt = now,
                        RevocationReason = SessionRevocationReason.ParentSessionRevoked,
                    },
                };

                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.ParentSessionInactive,
                    }
                );
            }

            if (session.AbsoluteExpiresAt <= now)
            {
                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.AbsoluteExpired,
                    }
                );
            }

            if (session.IdleExpiresAt <= now)
            {
                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = false,
                        FailureReason = SessionRefreshFailureReason.IdleExpired,
                    }
                );
            }

            if (request.PresentedGeneration == session.Generation)
            {
                var nextIdle = now + request.IdleLifetime;

                if (nextIdle > session.AbsoluteExpiresAt)
                {
                    nextIdle = session.AbsoluteExpiresAt;
                }

                var updated = stored with
                {
                    Session = session with
                    {
                        Generation = session.Generation + 1,
                        RotatedAt = now,
                        IdleExpiresAt = nextIdle,
                        DeviceMetadata = request.DeviceMetadata ?? session.DeviceMetadata,
                    },
                };

                _sessions[session.SessionId] = updated;

                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = true,
                        ReusedWithinGrace = false,
                        Record = updated,
                    }
                );
            }

            var withinGrace =
                request.PresentedGeneration == session.Generation - 1
                && request.GraceWindow > TimeSpan.Zero
                && session.RotatedAt is { } rotatedAt
                && rotatedAt + request.GraceWindow >= now;

            if (withinGrace)
            {
                if (request.GracePolicy == SessionGracePolicy.Conflict)
                {
                    return Task.FromResult(
                        new SessionStoreRotateResult
                        {
                            Succeeded = false,
                            FailureReason = SessionRefreshFailureReason.ConcurrentRefreshConflict,
                        }
                    );
                }

                return Task.FromResult(
                    new SessionStoreRotateResult
                    {
                        Succeeded = true,
                        ReusedWithinGrace = true,
                        Record = stored,
                    }
                );
            }

            _RevokeWithDescendantsLocked(session.SessionId, SessionRevocationReason.TokenReuse, now);

            return Task.FromResult(
                new SessionStoreRotateResult
                {
                    Succeeded = false,
                    FailureReason = SessionRefreshFailureReason.TokenReuseDetected,
                }
            );
        }
    }

    public Task<bool> IsActiveAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            return Task.FromResult(_IsChainActiveLocked(sessionId, _timeProvider.GetUtcNow()));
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
            var now = _timeProvider.GetUtcNow();

            if (!_sessions.TryGetValue(sessionId, out var stored) || !_IsSingleRowActiveLocked(stored.Session, now))
            {
                return Task.FromResult<SessionRecord?>(null);
            }

            var merged = AuthenticationJsonSerializer.MergeFactorProofs(stored.Session.FactorProofs, proofs);
            var updated = stored with { Session = stored.Session with { FactorProofs = merged } };
            _sessions[sessionId] = updated;

            return Task.FromResult<SessionRecord?>(updated.Session);
        }
    }

    public Task<bool> RevokeAsync(Guid sessionId, SessionRevocationReason reason, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var count = _RevokeWithDescendantsLocked(sessionId, reason, _timeProvider.GetUtcNow());
            return Task.FromResult(count > 0);
        }
    }

    public Task<int> RevokeAllForSubjectAsync(
        string subjectId,
        string? tenantId,
        SessionRevocationReason reason,
        Guid? exceptSessionId,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var matching = new List<Guid>();

            foreach (var stored in _sessions.Values)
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

                if (exceptSessionId is { } except && s.SessionId == except)
                {
                    continue;
                }

                matching.Add(s.SessionId);
            }

            var revoked = 0;

            foreach (var id in matching)
            {
                revoked += _RevokeWithDescendantsLocked(id, reason, now);
            }

            return Task.FromResult(revoked);
        }
    }

    public Task<IReadOnlyList<SessionRecord>> ListActiveForSubjectAsync(
        string subjectId,
        string? tenantId,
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

                if (_IsSingleRowActiveLocked(s, now))
                {
                    list.Add(s);
                }
            }

            list.Sort(static (a, b) => b.CreatedAt.CompareTo(a.CreatedAt));
            return Task.FromResult<IReadOnlyList<SessionRecord>>(list);
        }
    }

    public Task<int> PurgeExpiredAsync(TimeSpan revokedRetention, int batchSize, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_gate)
        {
            var now = _timeProvider.GetUtcNow();
            var revokedCutoff = now - revokedRetention;
            var toRemove = new List<Guid>();

            foreach (var (id, stored) in _sessions)
            {
                var s = stored.Session;

                if (
                    s.AbsoluteExpiresAt <= now
                    || s.IdleExpiresAt <= now
                    || (s.RevokedAt is { } revokedAt && revokedAt <= revokedCutoff)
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

    private bool _IsChainActiveLocked(Guid sessionId, DateTimeOffset now)
    {
        var depth = 0;
        var currentId = sessionId;

        while (depth <= SessionFieldLimits.MaxActorChainDepth)
        {
            if (!_sessions.TryGetValue(currentId, out var stored) || !_IsSingleRowActiveLocked(stored.Session, now))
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

    private int _RevokeWithDescendantsLocked(Guid rootSessionId, SessionRevocationReason reason, DateTimeOffset now)
    {
        var revoked = 0;
        var queue = new Queue<(Guid Id, SessionRevocationReason Reason)>();
        queue.Enqueue((rootSessionId, reason));

        while (queue.Count > 0)
        {
            var (currentId, currentReason) = queue.Dequeue();

            if (_sessions.TryGetValue(currentId, out var stored) && !stored.Session.IsRevoked)
            {
                _sessions[currentId] = stored with
                {
                    Session = stored.Session with { RevokedAt = now, RevocationReason = currentReason },
                };
                revoked++;
            }

            foreach (var candidate in _sessions.Values)
            {
                if (!candidate.Session.IsRevoked && candidate.Session.Impersonation?.ImpersonatorSessionId == currentId)
                {
                    queue.Enqueue((candidate.Session.SessionId, SessionRevocationReason.ParentSessionRevoked));
                }
            }
        }

        return revoked;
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
