// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Threading.Channels;
using Headless.Context;
using Headless.Http;
using Headless.Idempotency;
using Headless.Primitives;
using Headless.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using IdempotencyMiddleware = Headless.Idempotency.IdempotencyMiddleware;

namespace Tests;

public sealed class IdempotencyMiddlewareTests : IdempotencyMiddlewareTestBase
{
    // ── pass-through ──────────────────────────────────────────────────────────

    [Fact]
    public async Task should_pass_through_without_store_call_when_idempotency_key_header_is_missing()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext();
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeTrue();
        operations.ReceivedCalls().Should().BeEmpty();
        context.GetHttpIdempotencyContext().Should().BeNull();
    }

    [Fact]
    public async Task should_pass_through_without_store_call_when_method_is_not_in_methods_set()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1", method: "GET");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeTrue();
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_pass_through_without_store_call_when_key_is_whitespace_or_empty(string key)
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: key);
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeTrue();
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_through_when_only_tenant_is_present_and_require_user_identity_is_true()
    {
        var operations = CreateAdmittingOperations();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns((UserId?)null);
        var middleware = CreateMiddleware(operations: operations, currentUser: user);
        var nextCalled = false;

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeTrue();
        operations.ReceivedCalls().Should().BeEmpty();
    }

    // ── key and admission arguments ──────────────────────────────────────────

    [Fact]
    public async Task should_admit_sha256_hex_of_user_method_path_query_and_header_without_tenant()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1", method: "post");
        context.Request.QueryString = new QueryString("?mode=a");
        IHttpIdempotencyContext? seen = null;

        await middleware.InvokeAsync(context, ctx => _Run(() => seen = ctx.GetHttpIdempotencyContext()));

        const string scope = "idem:v2:2:u1:4:POST:8:/v1/test:7:?mode=a:2:k1";
        var expectedKey = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(scope)));
        AdmittedKeys(operations).Should().Equal(expectedKey);
        seen.Should().NotBeNull();
        seen!.Scope.Should().Be(scope);
        seen.HeaderKey.Should().Be("k1");
        seen.Key.Should().Be(expectedKey);
    }

    [Fact]
    public async Task should_use_empty_user_segment_when_only_tenant_is_present_and_require_user_identity_is_false()
    {
        var operations = CreateAdmittingOperations();
        var user = Substitute.For<ICurrentUser>();
        user.UserId.Returns((UserId?)null);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { RequireUserIdentity = false }),
            operations: operations,
            currentUser: user
        );
        IHttpIdempotencyContext? seen = null;

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
            _Run(() => seen = ctx.GetHttpIdempotencyContext())
        );

        seen!.Scope.Should().Be("idem:v2:0::4:POST:8:/v1/test:0::2:k1");
    }

    [Fact]
    public async Task should_keep_store_key_at_64_characters_when_header_is_255_characters_on_a_500_character_path()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var header = new string('h', 255);
        var path = "/" + new string('p', 499);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: header, path: path), _ => Task.CompletedTask);

        var key = AdmittedKeys(operations).Should().ContainSingle().Which;
        key.Should().HaveLength(64).And.MatchRegex("^[0-9a-f]{64}$");
    }

    [Fact]
    public async Task should_admit_with_contract_lease_retention_and_body_fingerprint()
    {
        var operations = CreateAdmittingOperations();
        var options = new HttpIdempotencyOptions
        {
            InFlightLease = TimeSpan.FromSeconds(42),
            Retention = TimeSpan.FromHours(3),
        };
        var middleware = CreateMiddleware(options: Monitor(options), operations: operations);
        byte[] body = [1, 2, 3];

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1", body: body), _ => Task.CompletedTask);

        await operations
            .Received(1)
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Is(FingerprintOf(body)),
                Arg.Is<string?>(IdempotencyResponseSnapshot.Contract),
                Arg.Is<TimeSpan?>(TimeSpan.FromSeconds(42)),
                Arg.Is<TimeSpan?>(TimeSpan.FromHours(3)),
                Arg.Any<CancellationToken>()
            );
    }

    // ── admitted → execute + complete ────────────────────────────────────────

    [Fact]
    public async Task should_set_idempotency_context_before_handler_and_complete_with_captured_response()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1", body: [1, 2, 3]);
        IHttpIdempotencyContext? seen = null;

        await middleware.InvokeAsync(context, async ctx =>
        {
            seen = ctx.GetHttpIdempotencyContext();
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.Headers.ContentType = "application/json";
            await ctx.Response.WriteAsync("{\"id\":1}", AbortToken);
        });

        seen.Should().NotBeNull();
        seen!.IsTakeover.Should().BeFalse();
        seen.Generation.Should().Be(seen.Admission.Generation);
        seen.Admission.Key.Key.Should().Be(seen.Key);
        seen.Admission.IsAdmitted.Should().BeTrue();

        var complete = operations
            .ReceivedCalls()
            .Should()
            .ContainSingle(c => c.GetMethodInfo().Name == nameof(IIdempotentOperations.CompleteAsync))
            .Which.GetArguments();

        complete[0].Should().BeSameAs(seen.Admission);
        complete.Should().HaveElementAt(2, IdempotencyResponseSnapshot.Contract);
        complete[3].Should().BeNull("the admission's retention applies");
        complete.Should().HaveElementAt(4, CancellationToken.None, "a client disconnect must not strand the admission");

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);

        var stored = (ReadOnlyMemory<byte>)complete[1]!;
        var snapshot = IdempotencyResponseSnapshot.Decode(stored);
        snapshot.StatusCode.Should().Be(201);
        snapshot.Headers.Should().ContainKey("Content-Type");
        Encoding.UTF8.GetString(snapshot.Body.Span).Should().Be("{\"id\":1}");
    }

    [Fact]
    public async Task should_complete_with_captured_response_when_handler_disposes_the_response_body()
    {
        // A StreamWriter (or a compression stream) over Response.Body disposes it by default; Kestrel's own response
        // stream ignores that, so the middleware must still store what the handler sent.
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1", body: [1, 2, 3]);
        var originalBody = (MemoryStream)context.Response.Body;

        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await using var writer = new StreamWriter(ctx.Response.Body);
            await writer.WriteAsync("{\"id\":1}");
        });

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        var complete = operations
            .ReceivedCalls()
            .Should()
            .ContainSingle(c => c.GetMethodInfo().Name == nameof(IIdempotentOperations.CompleteAsync))
            .Which.GetArguments();
        var snapshot = IdempotencyResponseSnapshot.Decode((ReadOnlyMemory<byte>)complete[1]!);
        snapshot.StatusCode.Should().Be(201);
        Encoding.UTF8.GetString(snapshot.Body.Span).Should().Be("{\"id\":1}");
        Encoding.UTF8.GetString(originalBody.ToArray()).Should().Be("{\"id\":1}");
    }

    [Fact]
    public async Task should_expose_takeover_flag_to_the_handler()
    {
        var operations = CreateAdmittingOperations(isTakeover: true);
        var middleware = CreateMiddleware(operations: operations);
        bool? takeover = null;

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
            _Run(() => takeover = ctx.GetHttpIdempotencyContext()!.IsTakeover)
        );

        takeover.Should().BeTrue();
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    [InlineData(401)]
    public async Task should_release_instead_of_complete_when_default_predicate_rejects_status(int status)
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
            _Run(() => ctx.Response.StatusCode = status)
        );

        await operations.Received(1).ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Is(CancellationToken.None));
        await operations
            .DidNotReceive()
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_complete_422_response_using_default_predicate()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
            _Run(() => ctx.Response.StatusCode = 422)
        );

        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
    }

    [Fact]
    public async Task should_release_when_consumer_predicate_rejects_a_2xx_response()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { ShouldCacheResponse = _ => false }),
            operations: operations
        );

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
            _Run(() => ctx.Response.StatusCode = 200)
        );

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
    }

    [Theory]
    [InlineData("no-store")]
    [InlineData("private")]
    [InlineData("No-Store")]
    [InlineData("max-age=0, no-store")]
    [InlineData("private, max-age=60")]
    public async Task should_release_instead_of_complete_when_a_2xx_response_forbids_storing_it(string cacheControl)
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers.CacheControl = cacheControl;
            await ctx.Response.WriteAsync("{\"secret\":\"s1\"}", AbortToken);
        });

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync))
            .Should()
            .Be(0, "the body must not be stored");
    }

    [Fact]
    public async Task should_release_instead_of_complete_when_a_2xx_response_sets_a_cookie()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Cookies.Append("refresh", "r1");
            await ctx.Response.WriteAsync("{\"id\":1}", AbortToken);
        });

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync))
            .Should()
            .Be(0, "a replay would drop the cookie");
    }

    [Fact]
    public async Task should_complete_a_2xx_response_with_a_cacheable_cache_control_using_default_predicate()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;
            ctx.Response.Headers.CacheControl = "no-cache, max-age=0";
            await ctx.Response.WriteAsync("{\"id\":1}", AbortToken);
        });

        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("no-store", false)]
    public async Task should_judge_the_endpoint_cache_control_not_a_default_added_when_the_response_started(
        string? endpointCacheControl,
        bool stored
    )
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status200OK;

            if (endpointCacheControl is not null)
            {
                ctx.Response.Headers.CacheControl = endpointCacheControl;
            }

            await ctx.Response.WriteAsync("{\"id\":1}", AbortToken);

            // The first write starts the response, and UseHeadless()'s no-cache middleware, which wraps this one, fills
            // a missing Cache-Control from Response.OnStarting.
            var started = new StartedResponseFeature { StatusCode = StatusCodes.Status200OK };
            started.Headers.CacheControl = endpointCacheControl ?? "no-cache,no-store,must-revalidate";
            ctx.Features.Set<IHttpResponseFeature>(started);
        });

        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(stored ? 1 : 0);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(stored ? 0 : 1);
    }

    [Fact]
    public async Task should_store_a_no_store_cookie_setting_response_without_its_cookie_when_consumer_predicate_accepts_it()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { ShouldCacheResponse = _ => true }),
            operations: operations
        );

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            ctx.Response.Headers.CacheControl = "no-store";
            ctx.Response.Headers.Append("Set-Cookie", "session=abc");
            await ctx.Response.WriteAsync("{\"id\":1}", AbortToken);
        });

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        var complete = operations
            .ReceivedCalls()
            .Should()
            .ContainSingle(c => c.GetMethodInfo().Name == nameof(IIdempotentOperations.CompleteAsync))
            .Which.GetArguments();
        var snapshot = IdempotencyResponseSnapshot.Decode((ReadOnlyMemory<byte>)complete[1]!);
        snapshot.StatusCode.Should().Be(201);
        snapshot.Headers.Should().ContainKey("Cache-Control").And.NotContainKey("Set-Cookie");
    }

    [Fact]
    public async Task should_settle_the_key_on_a_stored_409_when_a_successful_response_exceeds_the_capture_cap()
    {
        // given - releasing the key here let a retry run the handler again after its side effects had committed
        var operations = CreateAdmittingOperations();
        ReadOnlyMemory<byte> stored = default;
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => stored = payload.ToArray()),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MaxBodySizeForHashing = 8 }),
            operations: operations
        );
        var context = CreateContext(idempotencyKey: "k1");

        // when
        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync(new string('x', 64), AbortToken);
        });

        // then - the caller still gets its 200, and the key holds a 409 a retry will replay
        context.Response.StatusCode.Should().Be(200);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
        var snapshot = IdempotencyResponseSnapshot.Decode(stored);
        snapshot.StatusCode.Should().Be(409);
        Encoding
            .UTF8.GetString(snapshot.Body.Span)
            .Should()
            .Contain(HttpIdempotencyErrors.Codes.IdempotencyResponseTooLarge);
    }

    [Fact]
    public async Task should_release_when_an_unsuccessful_response_exceeds_the_capture_cap()
    {
        // given - a failed request has nothing to protect, so its key is freed for a retry as before
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MaxBodySizeForHashing = 8 }),
            operations: operations
        );

        // when
        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsync(new string('x', 64), AbortToken);
        });

        // then
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
    }

    [Fact]
    public async Task should_release_and_rethrow_when_handler_throws()
    {
        var operations = CreateAdmittingOperations();
        operations
            .ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IdempotentLeaseStatus>>(_ => throw new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        var originalBody = context.Response.Body;

        var act = () => middleware.InvokeAsync(context, _ => throw new TimeoutException("handler"));

        // The handler's exception propagates, not the release failure.
        await act.Should().ThrowAsync<TimeoutException>();
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        context.Response.Body.Should().BeSameAs(originalBody);
    }

    [Fact]
    public async Task should_answer_409_in_flight_when_the_handler_fence_reports_a_stale_admission()
    {
        var operations = CreateAdmittingOperations();
        operations
            .ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromResult(IdempotentLeaseStatus.Stale));
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        var originalBody = context.Response.Body;

        await middleware.InvokeAsync(context, ctx =>
        {
            var own = ctx.GetHttpIdempotencyContext()!.Admission;
            throw new StaleAdmissionException(own.Key, own.Generation!.Value, IdempotentLeaseStatus.Stale);
        });

        context.Response.Body.Should().BeSameAs(originalBody);
        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        var body = await ReadResponseAsync(context);
        body.Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyInFlight);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
    }

    [Fact]
    public async Task should_rethrow_a_stale_admission_when_the_handler_already_started_the_response()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        var act = () => middleware.InvokeAsync(context, ctx =>
            {
                var own = ctx.GetHttpIdempotencyContext()!.Admission;
                throw new StaleAdmissionException(own.Key, own.Generation!.Value, IdempotentLeaseStatus.Stale);
            });

        await act.Should().ThrowAsync<StaleAdmissionException>();
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task should_rethrow_stale_admission_from_another_operation_or_generation(bool differentKey)
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");

        var act = () => middleware.InvokeAsync(context, ctx =>
            {
                var own = ctx.GetHttpIdempotencyContext()!.Admission;
                var key = differentKey ? new IdempotencyKey(own.Key.TenantId, "nested-operation-key") : own.Key;
                var generation = differentKey ? own.Generation!.Value : own.Generation!.Value + 1;
                throw new StaleAdmissionException(key, generation, IdempotentLeaseStatus.Stale);
            });

        await act.Should().ThrowAsync<StaleAdmissionException>();
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
    }

    [Theory]
    [InlineData(OnStoreErrorBehavior.Throw)]
    [InlineData(OnStoreErrorBehavior.FailOpen)]
    public async Task should_log_and_swallow_stale_lease_on_completion_whatever_on_store_error_says(
        OnStoreErrorBehavior behavior
    )
    {
        var operations = CreateAdmittingOperations();
        _CompleteThrows(
            operations,
            new StaleAdmissionException(new IdempotencyKey(TestTenant, "k"), 1, IdempotentLeaseStatus.Stale)
        );
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { OnStoreError = behavior }),
            operations: operations
        );

        var act = () =>
            middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
                _Run(() => ctx.Response.StatusCode = 201)
            );

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_throw_completion_failure_when_on_store_error_is_throw_and_response_not_started()
    {
        var operations = CreateAdmittingOperations();
        _CompleteThrows(operations, new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(operations: operations);

        var act = () =>
            middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
                _Run(() => ctx.Response.StatusCode = 201)
            );

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("store down");
    }

    [Fact]
    public async Task should_log_completion_failure_when_on_store_error_is_fail_open()
    {
        var operations = CreateAdmittingOperations();
        _CompleteThrows(operations, new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { OnStoreError = OnStoreErrorBehavior.FailOpen }),
            operations: operations
        );

        var act = () =>
            middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
                _Run(() => ctx.Response.StatusCode = 201)
            );

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task should_log_and_swallow_completion_failure_after_response_started_even_when_on_store_error_is_throw()
    {
        var operations = CreateAdmittingOperations();
        _CompleteThrows(operations, new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        context.Features.Set<IHttpResponseFeature>(new StartedResponseFeature());

        var act = () => middleware.InvokeAsync(context, ctx => _Run(() => ctx.Response.StatusCode = 201));

        await act.Should().NotThrowAsync();
    }

    // ── replay ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_replay_stored_response_without_calling_next()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, key =>
            Replay(
                key,
                new IdempotencyResponseSnapshot
                {
                    StatusCode = 201,
                    Headers = new(StringComparer.OrdinalIgnoreCase)
                    {
                        ["Content-Type"] = ["application/json"],
                        ["Set-Cookie"] = ["leaked=1"],
                    },
                    Body = new byte[] { 10, 20, 30 },
                }
            )
        );
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1", body: [1, 2, 3]);
        context.Response.Headers.ContentType = "text/plain"; // set by upstream middleware; must not leak
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(201);
        context.Response.Headers[HttpHeaderNames.IdempotentReplayed].ToString().Should().Be("true");
        context.Response.Headers.ContentType.ToString().Should().Be("application/json");
        context.Response.Headers.Should().NotContainKey("Set-Cookie", "replay filters through the allowlist");
        context.Response.ContentLength.Should().Be(3);
        context.Response.Body.Position = 0;
        ((MemoryStream)context.Response.Body).ToArray().Should().Equal(10, 20, 30);
        context.GetHttpIdempotencyContext().Should().BeNull();
    }

    // ── conflict ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_return_422_key_reused_when_fingerprint_conflicts()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, FingerprintConflict);
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(422);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyKeyReused);
    }

    [Fact]
    public async Task should_return_409_key_reused_when_mismatch_status_code_is_409()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, FingerprintConflict);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MismatchStatusCode = 409 }),
            operations: operations
        );
        var context = CreateContext(idempotencyKey: "k1");

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        context.Response.StatusCode.Should().Be(409);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyKeyReused);
    }

    [Fact]
    public async Task should_report_contract_conflict_as_key_reused_without_running_handler()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, key =>
            IdempotentAdmission.ContractConflict(
                new IdempotencyKey(TestTenant, key),
                IdempotencyFingerprint.Compute("x"),
                "headless.api.idempotency.response/v0"
            )
        );
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(422);
    }

    // ── in flight ────────────────────────────────────────────────────────────

    [Fact]
    public async Task should_return_409_in_flight_when_strategy_is_reject()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight);
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(409);
        var body = await ReadResponseAsync(context);
        body.Should()
            .Contain(HttpIdempotencyErrors.Codes.IdempotencyInFlight)
            .And.NotContain(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
        AdmittedKeys(operations).Should().ContainSingle("Reject never polls");
    }

    [Fact]
    public async Task should_poll_and_replay_when_wait_and_replay_and_running_attempt_completes()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight, InFlight, key =>
            Replay(key, new IdempotencyResponseSnapshot { StatusCode = 201, Body = new byte[] { 7 } })
        );
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        var invocation = middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));
        await AdvancePollsAsync(time, 2);
        await invocation.Bounded();

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(201);
        context.Response.Headers[HttpHeaderNames.IdempotentReplayed].ToString().Should().Be("true");
        AdmittedKeys(operations).Should().HaveCount(3).And.OnlyContain(k => k == AdmittedKeys(operations)[0]);
    }

    [Fact]
    public async Task should_run_handler_as_takeover_when_wait_and_replay_poll_is_admitted()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        AdmitReturns(operations, InFlight, key => Admitted(key, IdempotencyFingerprint.Compute("x"), isTakeover: true));
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );
        bool? takeover = null;

        var invocation = middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
        {
            takeover = ctx.GetHttpIdempotencyContext()!.IsTakeover;
            ctx.Response.StatusCode = 201;
            return Task.CompletedTask;
        });
        await AdvancePollsAsync(time, 1);
        await invocation.Bounded();

        takeover.Should().BeTrue();
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
    }

    [Fact]
    public async Task should_return_409_in_flight_timeout_when_wait_and_replay_budget_ends()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight);
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromMilliseconds(300))),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");

        var invocation = middleware.InvokeAsync(context, _ => Task.CompletedTask);
        await AdvancePollsAsync(time, 3);
        await invocation.Bounded();

        context.Response.StatusCode.Should().Be(409);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
        AdmittedKeys(operations).Should().HaveCount(4, "the waiter admits once, then on each of its three polls");
        (time.GetUtcNow() - TestNow).Should().Be(TimeSpan.FromMilliseconds(300), "the polls spend exactly the budget");
    }

    [Fact]
    public async Task should_peek_each_tick_and_skip_the_admission_while_still_pending()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight);
        PeekReturns(operations, IdempotencyPeekStatus.Pending);
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromMilliseconds(300))),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");

        var invocation = middleware.InvokeAsync(context, _ => Task.CompletedTask);
        await AdvancePollsAsync(time, 3);
        await invocation.Bounded();

        context.Response.StatusCode.Should().Be(409);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
        AdmittedKeys(operations).Should().ContainSingle("every poll tick found the peek still pending");
        CallCount(operations, nameof(IIdempotentOperations.PeekAsync))
            .Should()
            .Be(3, "the waiter peeks on every poll before giving up");
    }

    [Fact]
    public async Task should_admit_again_only_once_the_peek_reports_the_key_settled()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight, key =>
            Replay(key, new IdempotencyResponseSnapshot { StatusCode = 201, Body = new byte[] { 7 } })
        );
        PeekReturns(
            operations,
            IdempotencyPeekStatus.Pending,
            IdempotencyPeekStatus.Pending,
            IdempotencyPeekStatus.Completed
        );
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");

        var invocation = middleware.InvokeAsync(context, _ => Task.CompletedTask);
        await AdvancePollsAsync(time, 3);
        await invocation.Bounded();

        context.Response.StatusCode.Should().Be(201);
        AdmittedKeys(operations)
            .Should()
            .HaveCount(2, "only the peek that reported a settled key triggers a re-admission");
        CallCount(operations, nameof(IIdempotentOperations.PeekAsync)).Should().Be(3);
    }

    [Fact]
    public async Task should_take_the_key_once_the_peek_reports_it_released_before_the_holders_lease_ends()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        AdmitReturns(operations, InFlight, key =>
            Admitted(key, IdempotencyFingerprint.Compute("x"), isTakeover: false)
        );
        PeekReturns(operations, IdempotencyPeekStatus.Pending, IdempotencyPeekStatus.Released);
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );
        var handlerRan = false;

        var invocation = middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), ctx =>
        {
            handlerRan = true;
            ctx.Response.StatusCode = 201;
            return Task.CompletedTask;
        });
        await AdvancePollsAsync(time, 2);
        await invocation.Bounded();

        handlerRan.Should().BeTrue("a released key is free, so the waiter runs the request instead of timing out");
        AdmittedKeys(operations).Should().HaveCount(2, "the released peek triggers the one re-admission");
        CallCount(operations, nameof(IIdempotentOperations.PeekAsync)).Should().Be(2);
    }

    [Fact]
    public async Task should_admit_directly_without_peeking_once_the_holders_lease_may_have_expired()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        var expiringHolder = IdempotentAdmission.InFlight(
            new IdempotencyKey(TestTenant, "k1"),
            IdempotencyFingerprint.Compute("any"),
            5,
            TestNow.AddMilliseconds(1)
        );
        AdmitReturns(
            operations,
            _ => expiringHolder,
            key => Replay(key, new IdempotencyResponseSnapshot { StatusCode = 201, Body = "\t"u8.ToArray() })
        );
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");

        var invocation = middleware.InvokeAsync(context, _ => Task.CompletedTask);
        await AdvancePollsAsync(time, 1);
        await invocation.Bounded();

        context.Response.StatusCode.Should().Be(201);
        CallCount(operations, nameof(IIdempotentOperations.PeekAsync))
            .Should()
            .Be(0, "a holder lease that ended during the wait re-admits directly instead of peeking");
        AdmittedKeys(operations).Should().HaveCount(2);
    }

    [Fact]
    public async Task should_propagate_peek_failure_when_on_store_error_is_throw()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight);
        operations
            .PeekAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<IdempotencyPeekStatus>(new InvalidOperationException("store down")));
        var middleware = CreateMiddleware(
            options: Monitor(_WaitAndReplay(TimeSpan.FromSeconds(10))),
            operations: operations,
            timeProvider: time
        );

        var invocation = middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), _ => Task.CompletedTask);
        await AdvancePollsAsync(time, 1);
        var act = () => invocation.Bounded();

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task should_return_409_in_flight_timeout_without_running_handler_when_poll_fails_and_fail_open()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, InFlight, _ => throw new InvalidOperationException("store down"));
        var options = _WaitAndReplay(TimeSpan.FromSeconds(10));
        options.OnStoreError = OnStoreErrorBehavior.FailOpen;
        var middleware = CreateMiddleware(options: Monitor(options), operations: operations, timeProvider: time);
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        var invocation = middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));
        await AdvancePollsAsync(time, 1);
        await invocation.Bounded();

        nextCalled.Should().BeFalse("another attempt holds the key, so running here could execute twice");
        context.Response.StatusCode.Should().Be(409);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyInFlightTimeout);
    }

    // ── store failure before the handler ─────────────────────────────────────

    [Fact]
    public async Task should_propagate_admission_failure_when_on_store_error_is_throw()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, _ => throw new InvalidOperationException("store down"));
        var middleware = CreateMiddleware(operations: operations);
        var nextCalled = false;

        var act = () => middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), _ => _Run(() => nextCalled = true));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("store down");
        nextCalled.Should().BeFalse();
    }

    [Fact]
    public async Task should_run_handler_unguarded_and_log_once_when_admission_fails_and_fail_open()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, _ => throw new InvalidOperationException("store down"));
        var logger = Substitute.For<ILogger<IdempotencyMiddleware>>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { OnStoreError = OnStoreErrorBehavior.FailOpen }),
            operations: operations,
            logger: logger
        );
        var context = CreateContext(idempotencyKey: "k1");
        var nextCalled = false;

        await middleware.InvokeAsync(context, ctx => _Run(() => nextCalled = true));

        nextCalled.Should().BeTrue();
        context.GetHttpIdempotencyContext().Should().BeNull();
        logger
            .ReceivedCalls()
            .Count(c =>
                string.Equals(c.GetMethodInfo().Name, nameof(ILogger.Log), StringComparison.Ordinal)
                && (LogLevel)c.GetArguments()[0]! == LogLevel.Warning
            )
            .Should()
            .Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
    }

    [Fact]
    public async Task should_propagate_request_cancellation_even_when_fail_open()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var ctProvider = Substitute.For<ICancellationTokenProvider>();
        ctProvider.Token.Returns(cts.Token);
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(operations, _ => throw new OperationCanceledException(cts.Token));
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { OnStoreError = OnStoreErrorBehavior.FailOpen }),
            operations: operations,
            cancellationTokenProvider: ctProvider
        );
        var nextCalled = false;

        var act = () => middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), _ => _Run(() => nextCalled = true));

        await act.Should().ThrowAsync<OperationCanceledException>();
        nextCalled.Should().BeFalse();
    }

    // ── lease renewal ────────────────────────────────────────────────────────

    [Fact]
    public async Task should_renew_lease_every_third_of_in_flight_lease_while_handler_runs()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        var lease = TimeSpan.FromSeconds(30);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { InFlightLease = lease }),
            operations: operations,
            timeProvider: time
        );

        await middleware
            .InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
            {
                // Each renewal is followed by the loop arming its next delay, so the third timer proves the second
                // renewal already ran.
                for (var renewal = 0; renewal < 2; renewal++)
                {
                    (await time.WaitForTimerAsync(AbortToken)).Should().Be(lease / 3);
                    time.Advance(lease / 3);
                }

                (await time.WaitForTimerAsync(AbortToken)).Should().Be(lease / 3);
                CallCount(operations, "RenewAsync").Should().Be(2);
                ctx.Response.StatusCode = 201;
            })
            .Bounded();

        await operations
            .Received()
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Is(lease), Arg.Any<CancellationToken>());
        var renewals = CallCount(operations, "RenewAsync");

        // The loop was cancelled and awaited before InvokeAsync returned, so no timer is left for this advance to fire.
        time.Advance(lease * 3);
        CallCount(operations, "RenewAsync").Should().Be(renewals, "renewal stops once the handler returns");
    }

    [Theory]
    [InlineData(IdempotentLeaseStatus.Expired)]
    [InlineData(IdempotentLeaseStatus.Stale)]
    [InlineData(IdempotentLeaseStatus.Completed)]
    [InlineData(IdempotentLeaseStatus.Released)]
    public async Task should_stop_renewing_when_lease_is_lost(IdempotentLeaseStatus status)
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        var renewed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                renewed.TrySetResult();
                return new ValueTask<IdempotentLeaseRenewal>(new IdempotentLeaseRenewal(status, null));
            });
        var lease = TimeSpan.FromSeconds(30);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { InFlightLease = lease }),
            operations: operations,
            timeProvider: time
        );

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            await time.WaitForTimerAsync(AbortToken);
            time.Advance(lease / 3);
            await renewed.Task.Bounded();

            for (var i = 0; i < 5; i++)
            {
                time.Advance(lease / 3);
                // real-wait: a stopped loop creates no timer to await; each step gives a stray one time to renew
                await Task.Delay(20, AbortToken);
            }

            ctx.Response.StatusCode = 201;
        });

        CallCount(operations, "RenewAsync").Should().Be(1);
    }

    [Fact]
    public async Task should_not_stall_renewal_loop_when_a_renewal_blocks_past_its_timeout()
    {
        // A handler holding its fenced transaction blocks the renewal on the record row. The loop must give that call
        // up at the timeout, cancel it, and renew again on the next tick.
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        var firstCallCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        operations
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(ci =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    var token = ci.ArgAt<CancellationToken>(2);
                    token.Register(() => firstCallCancelled.TrySetResult());
                    return new ValueTask<IdempotentLeaseRenewal>(
                        Task.Delay(Timeout.Infinite, token)
                            .ContinueWith(
                                static _ => new IdempotentLeaseRenewal(IdempotentLeaseStatus.Current, null),
                                CancellationToken.None,
                                TaskContinuationOptions.ExecuteSynchronously,
                                TaskScheduler.Default
                            )
                    );
                }

                secondCall.TrySetResult();

                return new ValueTask<IdempotentLeaseRenewal>(
                    new IdempotentLeaseRenewal(IdempotentLeaseStatus.Current, TestNow.AddMinutes(1))
                );
            });
        var lease = TimeSpan.FromSeconds(30);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { InFlightLease = lease }),
            operations: operations,
            timeProvider: time
        );

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
        {
            // Tick one releases the first renewal, which blocks and arms its timeout timer; the timeout cancels it and
            // the loop arms the delay before the second renewal.
            for (var tick = 0; tick < 3; tick++)
            {
                await time.WaitForTimerAsync(AbortToken);
                time.Advance(lease / 3);
            }

            await secondCall.Task.Bounded();
            ctx.Response.StatusCode = 201;
        });

        Volatile.Read(ref calls).Should().BeGreaterThanOrEqualTo(2);
        await firstCallCancelled.Task.WaitAsync(TimeSpan.FromSeconds(5), AbortToken);
    }

    [Fact]
    public async Task should_complete_the_response_when_a_renewal_throws_before_returning_its_task()
    {
        // A store (or a decorator over it) that throws synchronously from RenewAsync must not fault the renewal loop:
        // the loop is awaited after the handler, and a faulted loop would fail a request whose work already committed
        // and leave the lease pending until it expires.
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        var calls = 0;
        var secondCall = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        operations
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns<ValueTask<IdempotentLeaseRenewal>>(_ =>
            {
                if (Interlocked.Increment(ref calls) == 2)
                {
                    secondCall.TrySetResult();
                }

                throw new InvalidOperationException("store unavailable");
            });
        var lease = TimeSpan.FromSeconds(30);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { InFlightLease = lease }),
            operations: operations,
            timeProvider: time
        );
        var context = CreateContext(idempotencyKey: "k1");

        await middleware.InvokeAsync(context, async ctx =>
        {
            for (var tick = 0; tick < 2; tick++)
            {
                await time.WaitForTimerAsync(AbortToken);
                time.Advance(lease / 3);
            }

            await secondCall.Task.Bounded();
            ctx.Response.StatusCode = 201;
        });

        Volatile.Read(ref calls).Should().BeGreaterThanOrEqualTo(2, "a failed renewal is retried on the next tick");
        context.Response.StatusCode.Should().Be(201);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(1);
    }

    // ── malformed header ─────────────────────────────────────────────────────

    [Theory]
    [InlineData("key\u0001value")]
    [InlineData("key\u007fvalue")]
    public async Task should_reject_with_400_when_key_contains_control_characters(string malformedKey)
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        var middleware = CreateMiddleware(operations: operations, problemDetailsCreator: creator);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: malformedKey), _ => Task.CompletedTask);

        creator
            .Received(1)
            .BadRequest(
                Arg.Any<string?>(),
                Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed)
            );
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_with_400_when_key_exceeds_255_characters()
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        var middleware = CreateMiddleware(operations: operations, problemDetailsCreator: creator);

        await middleware.InvokeAsync(CreateContext(idempotencyKey: new string('k', 256)), _ => Task.CompletedTask);

        creator
            .Received(1)
            .BadRequest(
                Arg.Any<string?>(),
                Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed)
            );
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_reject_with_400_when_key_is_multi_valued()
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        var middleware = CreateMiddleware(operations: operations, problemDetailsCreator: creator);
        var context = CreateContext(idempotencyKey: "a");
        context.Request.Headers.Append(HttpHeaderNames.IdempotencyKey, "b");

        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        creator
            .Received(1)
            .BadRequest(
                Arg.Any<string?>(),
                Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed)
            );
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reject_multi_valued_key_header_with_trailing_blank_as_malformed(bool keyRequired)
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { KeyRequired = keyRequired }),
            operations: operations,
            problemDetailsCreator: creator
        );
        var context = CreateContext(idempotencyKey: "order-1");
        context.Request.Headers.Append(HttpHeaderNames.IdempotencyKey, "   ");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        creator
            .Received(1)
            .BadRequest(
                Arg.Any<string?>(),
                Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed)
            );
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task should_reject_control_character_whitespace_key_as_malformed(bool keyRequired)
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { KeyRequired = keyRequired }),
            operations: operations,
            problemDetailsCreator: creator
        );
        var context = CreateContext(idempotencyKey: "\t");
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        creator
            .Received(1)
            .BadRequest(
                Arg.Any<string?>(),
                Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyMalformed)
            );
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_observe_faults_from_in_flight_renewal_when_handler_finishes()
    {
        var time = new TimerSignalingFakeTimeProvider(TestNow);
        var operations = CreateAdmittingOperations();
        var renewStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<IdempotentLeaseRenewal>? renewTcs = null;

        operations
            .RenewAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<TimeSpan>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                renewTcs = new TaskCompletionSource<IdempotentLeaseRenewal>(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                renewStarted.TrySetResult();
                return new ValueTask<IdempotentLeaseRenewal>(renewTcs.Task);
            });

        var lease = TimeSpan.FromSeconds(30);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { InFlightLease = lease }),
            operations: operations,
            timeProvider: time
        );

        var sentinel = new InvalidOperationException("late renewal store fault");
        var unobserved = new List<Exception>();
        EventHandler<UnobservedTaskExceptionEventArgs> onUnobserved = (_, args) =>
        {
            if (args.Exception.InnerExceptions.Any(e => ReferenceEquals(e, sentinel)))
            {
                unobserved.Add(args.Exception);
                args.SetObserved();
            }
        };

        TaskScheduler.UnobservedTaskException += onUnobserved;
        try
        {
            await runAndFaultAbandonedRenewalAsync();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= onUnobserved;
        }

        unobserved
            .Should()
            .BeEmpty("abandoning an in-flight renewal when the handler finishes must observe its faults");

        async Task runAndFaultAbandonedRenewalAsync()
        {
            await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1"), async ctx =>
            {
                await time.WaitForTimerAsync(AbortToken);
                time.Advance(lease / 3);
                await renewStarted.Task.Bounded();
                ctx.Response.StatusCode = StatusCodes.Status201Created;
            });

            renewTcs!.SetException(sentinel);
            renewTcs = null;
        }
    }

    [Fact]
    public async Task should_flush_and_capture_bytes_written_via_response_body_writer_without_explicit_flush()
    {
        var operations = CreateAdmittingOperations();
        byte[]? capturedPayload = null;
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => capturedPayload = payload.ToArray()),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k-writer");

        await middleware.InvokeAsync(context, ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            var payload = "hello-body-writer"u8;
            var span = ctx.Response.BodyWriter.GetSpan(payload.Length);
            payload.CopyTo(span);
            ctx.Response.BodyWriter.Advance(payload.Length);
            return Task.CompletedTask;
        });

        var liveBody = await ReadResponseAsync(context);
        liveBody.Should().Be("hello-body-writer");
        capturedPayload.Should().NotBeNull();
        var decoded = IdempotencyResponseSnapshot.Decode(capturedPayload!);
        System.Text.Encoding.UTF8.GetString(decoded.Body.Span).Should().Be("hello-body-writer");
    }

    [Fact]
    public void should_produce_distinct_scopes_when_segments_contain_colons_or_query_delimiters()
    {
        var options = new HttpIdempotencyOptions();
        var userA = Substitute.For<Headless.Context.ICurrentUser>();
        userA.UserId.Returns(new Headless.Primitives.UserId("alice"));
        var userB = Substitute.For<Headless.Context.ICurrentUser>();
        userB.UserId.Returns(new Headless.Primitives.UserId("alice:POST:/x"));

        var ctx = CreateContext();
        var pathColonA = IdempotencyRequestScope.Build(
            ctx,
            options,
            userA,
            "POST",
            "/v1/orders/123:cancel",
            "",
            "retry1"
        );
        var pathColonB = IdempotencyRequestScope.Build(
            ctx,
            options,
            userA,
            "POST",
            "/v1/orders/123",
            "",
            "cancel:retry1"
        );
        pathColonA.Should().NotBe(pathColonB);

        var querySplitA = IdempotencyRequestScope.Build(ctx, options, userA, "POST", "/items/?a=1", "", "k1");
        var querySplitB = IdempotencyRequestScope.Build(ctx, options, userA, "POST", "/items/", "?a=1", "k1");
        querySplitA.Should().NotBe(querySplitB);

        var userColonA = IdempotencyRequestScope.Build(ctx, options, userA, "POST", "/x:POST:/y", "", "k1");
        var userColonB = IdempotencyRequestScope.Build(ctx, options, userB, "POST", "/y", "", "k1");
        userColonA.Should().NotBe(userColonB);
    }

    [Fact]
    public async Task should_leave_detail_unset_so_problem_details_creator_promotes_localized_error_description()
    {
        var operations = CreateAdmittingOperations();
        var creator = CreateProblemDetailsCreator();
        string? observed413DetailBeforeNormalize = "not-called";
        creator
            .When(c => c.Normalize(Arg.Any<Microsoft.AspNetCore.Mvc.ProblemDetails>()))
            .Do(ci =>
            {
                var pd = ci.Arg<Microsoft.AspNetCore.Mvc.ProblemDetails>();
                observed413DetailBeforeNormalize = pd.Detail;
            });

        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MaxBodySizeForHashing = 4, KeyRequired = true }),
            operations: operations,
            problemDetailsCreator: creator
        );

        await middleware.InvokeAsync(CreateContext(), _ => Task.CompletedTask);
        creator
            .Received(1)
            .BadRequest(detail: null, Arg.Is<Error>(e => e.Code == HttpIdempotencyErrors.Codes.IdempotencyKeyRequired));

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k-large", body: new byte[16]), _ =>
            Task.CompletedTask
        );
        observed413DetailBeforeNormalize
            .Should()
            .BeNull("leaving Detail unset lets IProblemDetailsCreator.Normalize promote the localized error message");
    }

    // ── oversize body ────────────────────────────────────────────────────────

    [Fact]
    public async Task should_reject_with_413_without_store_call_when_body_exceeds_cap_and_behavior_is_reject()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MaxBodySizeForHashing = 4 }),
            operations: operations
        );
        var context = CreateContext(idempotencyKey: "k1", body: new byte[16]);
        var nextCalled = false;

        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(413);
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_pass_through_without_store_call_when_body_exceeds_cap_and_behavior_is_pass_through()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(
                new HttpIdempotencyOptions
                {
                    MaxBodySizeForHashing = 4,
                    OversizeBehavior = OversizeBehavior.PassThrough,
                }
            ),
            operations: operations
        );
        var nextCalled = false;

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1", body: new byte[16]), _ =>
            _Run(() => nextCalled = true)
        );

        nextCalled.Should().BeTrue();
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Theory]
    [InlineData(4)]
    [InlineData(5)]
    public async Task should_preserve_fingerprint_and_rewind_across_request_buffer_threshold(int threshold)
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { RequestBodyBufferThreshold = threshold }),
            operations: operations
        );
        byte[] body = [1, 2, 3, 4, 5, 6, 7, 8];
        byte[]? seenBody = null;

        await middleware.InvokeAsync(CreateContext(idempotencyKey: "k1", body: body), async ctx =>
        {
            await using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer, AbortToken);
            seenBody = buffer.ToArray();
        });

        seenBody.Should().Equal(body);
        await operations
            .Received(1)
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Is(FingerprintOf(body)),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public void should_hash_scope_to_lowercase_sha256_hex()
    {
        var key = IdempotencyMiddleware.HashScope("idem:u1:POST:/x:k");

        key.Should().Be(Convert.ToHexStringLower(SHA256.HashData("idem:u1:POST:/x:k"u8)));
        IdempotencyMiddleware.HashScope(new string('x', 5000)).Should().HaveLength(64);
    }

    [Fact]
    public async Task should_discard_unflushed_body_writer_bytes_and_restore_body_when_handler_throws()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var originalBody = new MemoryStream();
        var originalFeature = new StreamResponseBodyFeature(originalBody);
        var context = CreateContext(idempotencyKey: "k-bodywriter-throw");
        context.Features.Set<IHttpResponseBodyFeature>(originalFeature);

        var act = () => middleware.InvokeAsync(context, ctx =>
            {
                var span = ctx.Response.BodyWriter.GetSpan(16);
                "unflushed"u8.CopyTo(span);
                ctx.Response.BodyWriter.Advance("unflushed"u8.Length);
                throw new InvalidOperationException("handler boom");
            });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("handler boom");
        context.Features.Get<IHttpResponseBodyFeature>().Should().BeSameAs(originalFeature);
        originalBody.Length.Should().Be(0);
        await operations.Received(1).ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task should_complete_body_writer_cleanly_after_zero_advance_and_explicit_complete_async()
    {
        byte[]? captured1 = null;
        var operations1 = CreateAdmittingOperations();
        operations1
            .When(o =>
                _ = o.CompleteAsync(
                    Arg.Any<IdempotentAdmission>(),
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<string>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(ci => captured1 = ci.ArgAt<ReadOnlyMemory<byte>>(1).ToArray());
        var middleware1 = CreateMiddleware(operations: operations1);
        var context1 = CreateContext(idempotencyKey: "k-bodywriter-zero-advance");
        var original1 = new StreamResponseBodyFeature(new MemoryStream());
        context1.Features.Set<IHttpResponseBodyFeature>(original1);

        await middleware1.InvokeAsync(context1, ctx =>
        {
            _ = ctx.Response.BodyWriter.GetSpan(32);
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return Task.CompletedTask;
        });

        captured1.Should().NotBeNull();
        IdempotencyResponseSnapshot.Decode(captured1!).Body.IsEmpty.Should().BeTrue();
        context1.Features.Get<IHttpResponseBodyFeature>().Should().BeSameAs(original1);

        byte[]? captured2 = null;
        var operations2 = CreateAdmittingOperations();
        operations2
            .When(o =>
                _ = o.CompleteAsync(
                    Arg.Any<IdempotentAdmission>(),
                    Arg.Any<ReadOnlyMemory<byte>>(),
                    Arg.Any<string>(),
                    Arg.Any<TimeSpan?>(),
                    Arg.Any<CancellationToken>()
                )
            )
            .Do(ci => captured2 = ci.ArgAt<ReadOnlyMemory<byte>>(1).ToArray());
        var middleware2 = CreateMiddleware(operations: operations2);
        var context2 = CreateContext(idempotencyKey: "k-bodywriter-complete");
        var original2 = new StreamResponseBodyFeature(new MemoryStream());
        context2.Features.Set<IHttpResponseBodyFeature>(original2);

        await middleware2.InvokeAsync(context2, async ctx =>
        {
            var bytes = "explicit-complete"u8;
            bytes.CopyTo(ctx.Response.BodyWriter.GetSpan(bytes.Length));
            ctx.Response.BodyWriter.Advance(bytes.Length);
            await ctx.Response.CompleteAsync();
        });

        captured2.Should().NotBeNull();
        Encoding
            .UTF8.GetString(IdempotencyResponseSnapshot.Decode(captured2!).Body.Span)
            .Should()
            .Be("explicit-complete");
        context2.Features.Get<IHttpResponseBodyFeature>().Should().BeSameAs(original2);
    }

    [Fact]
    public async Task should_capture_and_settle_unflushed_body_writer_bytes_when_request_aborted_is_signaled_before_handler_returns()
    {
        byte[]? capturedPayload = null;
        var operations = CreateAdmittingOperations();
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => capturedPayload = payload.ToArray()),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        var middleware = CreateMiddleware(operations: operations);
        using var abortedCts = new CancellationTokenSource();
        var originalBody = new MemoryStream();
        var originalFeature = new StreamResponseBodyFeature(originalBody);
        var context = CreateContext(idempotencyKey: "k-bodywriter-aborted");
        context.RequestAborted = abortedCts.Token;
        context.Features.Set<IHttpResponseBodyFeature>(originalFeature);

        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            var payload = "committed-after-abort"u8;
            payload.CopyTo(ctx.Response.BodyWriter.GetSpan(payload.Length));
            ctx.Response.BodyWriter.Advance(payload.Length);
            await abortedCts.CancelAsync();
        });

        await operations.DidNotReceive().ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>());
        capturedPayload.Should().NotBeNull();
        var snapshot = IdempotencyResponseSnapshot.Decode(capturedPayload!);
        snapshot.StatusCode.Should().Be(StatusCodes.Status201Created);
        Encoding.UTF8.GetString(snapshot.Body.Span).Should().Be("committed-after-abort");
        Encoding.UTF8.GetString(originalBody.ToArray()).Should().Be("committed-after-abort");
        context.Features.Get<IHttpResponseBodyFeature>().Should().BeSameAs(originalFeature);
    }

    [Fact]
    public async Task should_settle_unreplayable_response_instead_of_releasing_when_body_writer_flush_throws_after_handler_succeeds()
    {
        byte[]? capturedPayload = null;
        var operations = CreateAdmittingOperations();
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => capturedPayload = payload.ToArray()),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        var middleware = CreateMiddleware(operations: operations);
        await using var failingTransport = new ThrowingWriteStream(new IOException("transport reset"));
        var originalFeature = new StreamResponseBodyFeature(failingTransport);
        var context = CreateContext(idempotencyKey: "k-bodywriter-transport-fail");
        context.Features.Set<IHttpResponseBodyFeature>(originalFeature);

        var act = () => middleware.InvokeAsync(context, ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                var payload = "committed-but-unflushable"u8;
                payload.CopyTo(ctx.Response.BodyWriter.GetSpan(payload.Length));
                ctx.Response.BodyWriter.Advance(payload.Length);
                return Task.CompletedTask;
            });

        await act.Should().ThrowAsync<IOException>().WithMessage("transport reset");
        await operations.DidNotReceive().ReleaseAsync(Arg.Any<IdempotentAdmission>(), Arg.Any<CancellationToken>());
        capturedPayload.Should().NotBeNull();
        var snapshot = IdempotencyResponseSnapshot.Decode(capturedPayload!);
        snapshot.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        Encoding
            .UTF8.GetString(snapshot.Body.Span)
            .Should()
            .Contain(HttpIdempotencyErrors.Codes.IdempotencyResponseTooLarge);
        context.Features.Get<IHttpResponseBodyFeature>().Should().BeSameAs(originalFeature);
    }

    [Fact]
    public async Task should_preserve_byte_order_when_mixing_unflushed_body_writer_with_response_body_and_send_file()
    {
        byte[]? capturedPayload = null;
        var operations = CreateAdmittingOperations();
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => capturedPayload = payload.ToArray()),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        var middleware = CreateMiddleware(operations: operations);
        var originalBody = new MemoryStream();
        var originalFeature = new StreamResponseBodyFeature(originalBody);
        var context = CreateContext(idempotencyKey: "k-mixed-writer-stream-sendfile");
        context.Features.Set<IHttpResponseBodyFeature>(originalFeature);

        var tempFile = Path.Combine(Path.GetTempPath(), $"headless-idem-sendfile-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(tempFile, "-FILE-", AbortToken);

        try
        {
            await middleware.InvokeAsync(context, async ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;

                // 1. Unflushed BodyWriter write before Response.Body.WriteAsync(byte[])
                "A"u8.CopyTo(ctx.Response.BodyWriter.GetSpan(1));
                ctx.Response.BodyWriter.Advance(1);
                await ctx.Response.Body.WriteAsync("B"u8.ToArray(), AbortToken);

                // 2. Unflushed BodyWriter write before synchronous Response.Body.Write(ReadOnlySpan<byte>)
                "C"u8.CopyTo(ctx.Response.BodyWriter.GetSpan(1));
                ctx.Response.BodyWriter.Advance(1);
                ctx.Response.Body.Write("D"u8);

                // 3. Unflushed BodyWriter write before SendFileAsync
                "E"u8.CopyTo(ctx.Response.BodyWriter.GetSpan(1));
                ctx.Response.BodyWriter.Advance(1);
                await ctx.Response.SendFileAsync(tempFile, 0, null, AbortToken);

                // 4. Unflushed BodyWriter write before Response.Body.WriteAsync(ReadOnlyMemory<byte>)
                "F"u8.CopyTo(ctx.Response.BodyWriter.GetSpan(1));
                ctx.Response.BodyWriter.Advance(1);
                await ctx.Response.Body.WriteAsync("G"u8.ToArray().AsMemory(), AbortToken);
            });
        }
        finally
        {
            File.Delete(tempFile);
        }

        Encoding.UTF8.GetString(originalBody.ToArray()).Should().Be("ABCDE-FILE-FG");
        capturedPayload.Should().NotBeNull();
        var snapshot = IdempotencyResponseSnapshot.Decode(capturedPayload!);
        Encoding.UTF8.GetString(snapshot.Body.Span).Should().Be("ABCDE-FILE-FG");
    }

    // ── start before the cache decision ──────────────────────────────────────

    [Fact]
    public async Task should_release_a_bodyless_2xx_when_an_on_starting_callback_sets_a_cookie()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);
        context.Response.OnStarting(() =>
        {
            context.Response.Headers.Append("Set-Cookie", "session=abc");
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, ctx => _Run(() => ctx.Response.StatusCode = 204));

        response.StartCount.Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(1);
        CallCount(operations, nameof(IIdempotentOperations.CompleteAsync)).Should().Be(0);
    }

    [Fact]
    public async Task should_store_the_endpoint_headers_not_the_ones_added_while_the_response_started()
    {
        ReadOnlyMemory<byte> stored = default;
        var operations = CreateAdmittingOperations();
        _CaptureCompletion(operations, payload => stored = payload);
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);
        context.Response.OnStarting(() =>
        {
            // What a no-cache default and a compressor do when a response with no body starts.
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.ContentEncoding = "br";
            return Task.CompletedTask;
        });

        await middleware.InvokeAsync(context, ctx => _Run(() => ctx.Response.StatusCode = 200));

        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        var snapshot = IdempotencyResponseSnapshot.Decode(stored);
        snapshot.StatusCode.Should().Be(200);
        snapshot.Body.Length.Should().Be(0);
        snapshot.Headers.Should().NotContainKey("Content-Encoding");
    }

    [Fact]
    public async Task should_start_and_store_a_204_when_the_client_aborted_before_the_handler_returned()
    {
        ReadOnlyMemory<byte> stored = default;
        var operations = CreateAdmittingOperations();
        _CaptureCompletion(operations, payload => stored = payload);
        var middleware = CreateMiddleware(operations: operations);
        using var abortedCts = new CancellationTokenSource();
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);
        context.RequestAborted = abortedCts.Token;

        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = 204;
            await abortedCts.CancelAsync();
        });

        response.StartCount.Should().Be(1);
        response.StartToken.Should().Be(CancellationToken.None);
        IdempotencyResponseSnapshot.Decode(stored).StatusCode.Should().Be(204);
    }

    [Theory]
    [InlineData(199)]
    [InlineData(300)]
    [InlineData(400)]
    [InlineData(404)]
    [InlineData(500)]
    public async Task should_leave_a_response_outside_2xx_unstarted(int statusCode)
    {
        var middleware = CreateMiddleware();
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);

        await middleware.InvokeAsync(context, ctx => _Run(() => ctx.Response.StatusCode = statusCode));

        response.StartCount.Should().Be(0);
        context.Response.HasStarted.Should().BeFalse();
    }

    [Fact]
    public async Task should_not_start_a_truncated_response_and_still_settle_it_on_a_409()
    {
        ReadOnlyMemory<byte> stored = default;
        var operations = CreateAdmittingOperations();
        _CaptureCompletion(operations, payload => stored = payload);
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { MaxBodySizeForHashing = 8 }),
            operations: operations
        );
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);

        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.Response.StatusCode = 200;
            await ctx.Response.WriteAsync(new string('x', 64), AbortToken);
        });

        response.StartCount.Should().Be(0);
        IdempotencyResponseSnapshot.Decode(stored).StatusCode.Should().Be(409);
    }

    [Fact]
    public async Task should_settle_on_a_409_and_rethrow_when_starting_the_response_throws()
    {
        ReadOnlyMemory<byte> stored = default;
        var operations = CreateAdmittingOperations();
        _CaptureCompletion(operations, payload => stored = payload);
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");
        using var response = new StartingResponseFeature();
        response.InstallOn(context);
        context.Response.OnStarting(() => throw new InvalidOperationException("start failed"));

        var act = () => middleware.InvokeAsync(context, ctx => _Run(() => ctx.Response.StatusCode = 204));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("start failed");
        CallCount(operations, nameof(IIdempotentOperations.ReleaseAsync)).Should().Be(0);
        IdempotencyResponseSnapshot.Decode(stored).StatusCode.Should().Be(409);
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    private sealed class ThrowingWriteStream(Exception failure) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw failure;

        public override Task FlushAsync(CancellationToken cancellationToken) => Task.FromException(failure);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw failure;

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            Task.FromException(failure);

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromException(failure);
    }

    private static Task _Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private static HttpIdempotencyOptions _WaitAndReplay(TimeSpan timeout)
    {
        return new HttpIdempotencyOptions
        {
            InFlightStrategy = InFlightStrategy.WaitAndReplay,
            InFlightLockTimeout = timeout,
        };
    }

    private static void _CompleteThrows(IIdempotentOperations operations, Exception exception)
    {
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns<ValueTask>(_ => throw exception);
    }

    private static void _CaptureCompletion(IIdempotentOperations operations, Action<ReadOnlyMemory<byte>> capture)
    {
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<ReadOnlyMemory<byte>>(payload => capture(payload.ToArray())),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
    }

    /// <summary>
    /// A response that behaves like a server's: <see cref="StartAsync"/> runs the <c>OnStarting</c> callbacks, newest
    /// first, and only then reports the response started. <see cref="DefaultHttpContext"/> does neither.
    /// </summary>
    private sealed class StartingResponseFeature : HttpResponseFeature, IHttpResponseBodyFeature, IDisposable
    {
        private readonly Stack<(Func<object, Task> Callback, object State)> _onStarting = new();
        private readonly MemoryStream _body = new();
        private bool _started;

        public int StartCount { get; private set; }

        public CancellationToken StartToken { get; private set; }

        public override bool HasStarted => _started;

        public Stream Stream => _body;

        public PipeWriter Writer => field ??= PipeWriter.Create(_body);

        public void InstallOn(HttpContext context)
        {
            context.Features.Set<IHttpResponseFeature>(this);
            context.Features.Set<IHttpResponseBodyFeature>(this);
        }

        public override void OnStarting(Func<object, Task> callback, object state) =>
            _onStarting.Push((callback, state));

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StartCount++;
            StartToken = cancellationToken;

            while (_onStarting.TryPop(out var registration))
            {
                await registration.Callback(registration.State);
            }

            _started = true;
        }

        public void DisableBuffering() { }

        public Task SendFileAsync(
            string path,
            long offset,
            long? count,
            CancellationToken cancellationToken = default
        ) => throw new NotSupportedException();

        public Task CompleteAsync() => Task.CompletedTask;

        public void Dispose() => _body.Dispose();
    }

    private sealed class StartedResponseFeature : HttpResponseFeature
    {
        public override bool HasStarted => true;
    }
}
