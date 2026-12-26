// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Security.Cryptography;
using Headless.Api;
using Headless.Context;
using Headless.Http;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.Primitives;
using Headless.Testing;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using IdempotencyMiddleware = Headless.Idempotency.IdempotencyMiddleware;

namespace Tests;

/// <summary>
/// Shared helpers for IdempotencyMiddleware unit tests. Centralizes the substitute graph (store, tenant, user, clock,
/// ct provider, logger) so individual tests override only the collaborators they care about.
/// </summary>
public abstract class IdempotencyMiddlewareTestBase : TestBase
{
    internal const string TestTenant = "t1";

    /// <summary>
    /// Where every test clock starts. The leases the helpers below return are relative to it, so a test that compares a
    /// lease with the clock must run the middleware on a fake clock started here.
    /// </summary>
    internal static readonly DateTimeOffset TestNow = new(2026, 1, 15, 12, 0, 0, TimeSpan.Zero);

    internal IdempotencyMiddleware CreateMiddleware(
        IOptionsMonitor<HttpIdempotencyOptions>? options = null,
        IIdempotentOperations? operations = null,
        IIdempotencyAdmissionAccessor? admissionAccessor = null,
        ICurrentTenant? currentTenant = null,
        ICurrentUser? currentUser = null,
        IOptions<HttpTenantResolutionOptions>? tenancyOptions = null,
        IProblemDetailsCreator? problemDetailsCreator = null,
        TimeProvider? timeProvider = null,
        ICancellationTokenProvider? cancellationTokenProvider = null,
        ILogger<IdempotencyMiddleware>? logger = null
    )
    {
        options ??= Monitor(new HttpIdempotencyOptions());
        operations ??= CreateAdmittingOperations();
        admissionAccessor ??= AsyncLocalIdempotencyAdmissionAccessor.Instance;

        // Default test identity: tenant "t1" + authenticated user "u1". A real user is the
        // default because HttpIdempotencyOptions.RequireUserIdentity defaults to true — anonymous
        // tenant-only requests fall through without applying idempotency. Tests exercising the
        // "no user" or "no tenant" branches pass explicit substitutes returning null.
        if (currentTenant is null)
        {
            currentTenant = Substitute.For<ICurrentTenant>();
            currentTenant.Id.Returns(TestTenant);
        }

        if (currentUser is null)
        {
            currentUser = Substitute.For<ICurrentUser>();
            currentUser.UserId.Returns(new UserId("u1"));
        }

        tenancyOptions ??= Options.Create(new HttpTenantResolutionOptions());
        problemDetailsCreator ??= CreateProblemDetailsCreator();
        timeProvider ??= new FakeTimeProvider(TestNow);

        if (cancellationTokenProvider is null)
        {
            cancellationTokenProvider = Substitute.For<ICancellationTokenProvider>();
            cancellationTokenProvider.Token.Returns(CancellationToken.None);
        }

        logger ??= LoggerFactory.CreateLogger<IdempotencyMiddleware>();

        return new IdempotencyMiddleware(
            options,
            operations,
            admissionAccessor,
            currentTenant,
            currentUser,
            tenancyOptions,
            problemDetailsCreator,
            timeProvider,
            cancellationTokenProvider,
            logger
        );
    }

    internal static IOptionsMonitor<HttpIdempotencyOptions> Monitor(HttpIdempotencyOptions options)
    {
        var monitor = Substitute.For<IOptionsMonitor<HttpIdempotencyOptions>>();
        monitor.CurrentValue.Returns(options);
        return monitor;
    }

    /// <summary>Problem-details creator whose results carry the status code and the first error code.</summary>
    internal static IProblemDetailsCreator CreateProblemDetailsCreator()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .Conflict(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(ci => new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Detail = ci.Arg<Error?>()?.Code,
            });
        creator
            .UnprocessableEntity(Arg.Any<IReadOnlyDictionary<string, IReadOnlyList<ValidationError>>>())
            .Returns(ci => new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Detail = ci.Arg<IReadOnlyDictionary<string, IReadOnlyList<ValidationError>>>().Values.First()[0].Code,
            });
        creator
            .BadRequest(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(ci => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Detail = ci.ArgAt<Error?>(1)?.Code,
            });
        // Like the real creator, writes the wire form of an error: an Error itself does not serialize.
        creator
            .When(x => x.Normalize(Arg.Any<ProblemDetails>()))
            .Do(ci =>
            {
                var extensions = ci.Arg<ProblemDetails>().Extensions;

                if (extensions.TryGetValue("error", out var value) && value is Error error)
                {
                    extensions["error"] = ProblemDetailsError.From(error);
                }
            });
        return creator;
    }

    /// <summary>A store that admits every request as its owner and accepts every renewal, completion, and release.</summary>
    internal static IIdempotentOperations CreateAdmittingOperations(bool isTakeover = false)
    {
        var operations = Substitute.For<IIdempotentOperations>();
        operations
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Any<IdempotencyFingerprint>(),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci => new ValueTask<IdempotentAdmission>(
                Admitted(ci.ArgAt<string>(0), ci.ArgAt<IdempotencyFingerprint>(1), isTakeover)
            ));
        operations
            .ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>())
            .Returns(new ValueTask<IdempotentLeaseStatus>(IdempotentLeaseStatus.Released));
        operations
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(
                new ValueTask<IdempotentLeaseRenewal>(
                    new IdempotentLeaseRenewal(IdempotentLeaseStatus.Current, TestNow.AddMinutes(1))
                )
            );
        return operations;
    }

    /// <summary>Makes every admission return the given admissions in order (the last repeats).</summary>
    internal static void AdmitReturns(
        IIdempotentOperations operations,
        params Func<string, IdempotentAdmission>[] steps
    )
    {
        var index = 0;
        operations
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Any<IdempotencyFingerprint>(),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ci =>
            {
                var step = steps[Math.Min(Interlocked.Increment(ref index) - 1, steps.Length - 1)];
                return new ValueTask<IdempotentAdmission>(step(ci.ArgAt<string>(0)));
            });
    }

    /// <summary>Makes every peek return the given statuses in order (the last repeats).</summary>
    internal static void PeekReturns(IIdempotentOperations operations, params IdempotencyPeekStatus[] steps)
    {
        var index = 0;
        operations
            .PeekAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                var step = steps[Math.Min(Interlocked.Increment(ref index) - 1, steps.Length - 1)];
                return new ValueTask<IdempotencyPeekStatus>(step);
            });
    }

    /// <summary>Fires the next <paramref name="count"/> waits of the wait-and-replay loop, each exactly when due.</summary>
    protected static async Task AdvancePollsAsync(TimerSignalingFakeTimeProvider time, int count)
    {
        for (var poll = 0; poll < count; poll++)
        {
            time.Advance(await time.WaitForTimerAsync(AbortToken));
        }
    }

    internal static IdempotencyFingerprint FingerprintOf(byte[] body)
    {
        return IdempotencyFingerprint.Compute(SHA256.HashData(body));
    }

    internal static IdempotentAdmission Admitted(
        string key,
        IdempotencyFingerprint fingerprint,
        bool isTakeover = false
    )
    {
        return IdempotentAdmission.Admitted(
            new IdempotencyKey(TestTenant, key),
            fingerprint,
            7,
            TestNow.AddMinutes(1),
            isTakeover,
            TimeSpan.FromHours(24)
        );
    }

    internal static IdempotentAdmission InFlight(string key)
    {
        return IdempotentAdmission.InFlight(
            new IdempotencyKey(TestTenant, key),
            IdempotencyFingerprint.Compute("any"),
            5,
            TestNow.AddMinutes(1)
        );
    }

    internal static IdempotentAdmission Replay(string key, IdempotencyResponseSnapshot snapshot)
    {
        return IdempotentAdmission.Replay(
            new IdempotencyKey(TestTenant, key),
            IdempotencyFingerprint.Compute("any"),
            new IdempotentResult(snapshot.Encode(), IdempotencyResponseSnapshot.Contract)
        );
    }

    internal static IdempotentAdmission FingerprintConflict(string key)
    {
        return IdempotentAdmission.FingerprintConflict(
            new IdempotencyKey(TestTenant, key),
            IdempotencyFingerprint.Compute("mine"),
            IdempotencyFingerprint.Compute("stored")
        );
    }

    protected static DefaultHttpContext CreateContext(
        string? idempotencyKey = null,
        string method = "POST",
        string path = "/v1/test",
        byte[]? body = null
    )
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddProblemDetails().BuildServiceProvider(),
        };
        ctx.Request.Method = method;
        ctx.Request.Path = path;
        ctx.Request.Body = body is { Length: > 0 } ? new MemoryStream(body) : new MemoryStream();
        ctx.Response.Body = new MemoryStream();

        if (idempotencyKey is not null)
        {
            ctx.Request.Headers.Append(HttpHeaderNames.IdempotencyKey, idempotencyKey);
        }

        return ctx;
    }

    protected static async Task<string> ReadResponseAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return await reader.ReadToEndAsync();
    }

    /// <summary>The idempotency keys the store was asked to admit, in call order.</summary>
    internal static List<string> AdmittedKeys(IIdempotentOperations operations)
    {
        return
        [
            .. operations
                .ReceivedCalls()
                .Where(c =>
                    string.Equals(
                        c.GetMethodInfo().Name,
                        nameof(IIdempotentOperations.AdmitAsync),
                        StringComparison.Ordinal
                    )
                )
                .Select(c => (string)c.GetArguments()[0]!),
        ];
    }

    internal static int CallCount(IIdempotentOperations operations, string method)
    {
        return operations
            .ReceivedCalls()
            .Count(c => string.Equals(c.GetMethodInfo().Name, method, StringComparison.Ordinal));
    }
}
