// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data;
using System.Net;
using System.Text;
using Headless.Http;
using Headless.Idempotency;
using Headless.MultiTenancy;
using Headless.Sql.PostgreSql;
using Headless.Testing.Tests;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Tests;

/// <summary>
/// End-to-end proof of HTTP response-replay scrubbing against a real PostgreSQL store and enlisted
/// <see cref="IUnitOfWork" /> transactions: tagging settled responses, replacing payloads atomically on erasure,
/// replaying the replacement without re-executing the handler, preserving fingerprint/other records/other tenants, and
/// leaving the original response intact on rollback.
/// </summary>
[Collection<ResponseReplayPostgreSqlFixture>]
public sealed class IdempotencyScrubEndToEndTests(ResponseReplayPostgreSqlFixture fixture) : TestBase
{
    [Fact]
    public async Task should_scrub_tagged_settled_http_responses_atomically_on_erasure_and_preserve_non_matching_and_rollback()
    {
        var subjectId = Guid.NewGuid().ToString("N");
        var subjectTag = $"subject:{subjectId}";
        var otherSubjectTag = $"subject:{Guid.NewGuid():N}";
        var tenantA = $"tenant-a-{Guid.NewGuid():N}";
        var tenantB = $"tenant-b-{Guid.NewGuid():N}";

        var keySubjectPost = $"idem-subj-post-{Guid.NewGuid():N}";
        var keySubjectPatch = $"idem-subj-patch-{Guid.NewGuid():N}";
        var keySameTenantOther = $"idem-other-{Guid.NewGuid():N}";
        var keyOtherTenant = $"idem-tenant-b-{Guid.NewGuid():N}";
        var nonHttpKey = $"non-http-{Guid.NewGuid():N}";

        var handlerExecutions = 0;

        await using var app = await IdempotencyTestApp.CreateAsync(
            fixture.ConfigureStore,
            mapAdditionalEndpoints: endpoints =>
            {
                // POST endpoint tags via IHttpIdempotencyContext (persisted by middleware before settlement).
                endpoints.MapPost("/subjects", async (HttpContext ctx) =>
                {
                    var count = Interlocked.Increment(ref handlerExecutions);
                    using var reader = new StreamReader(ctx.Request.Body, leaveOpen: true);
                    var body = await reader.ReadToEndAsync();
                    var tag = ctx.Request.Headers["X-Subject-Tag"].ToString();
                    ctx.GetHttpIdempotencyContext()?.AddTag(tag);

                    ctx.Response.StatusCode = StatusCodes.Status201Created;
                    ctx.Response.ContentType = "application/json";
                    await ctx.Response.WriteAsync(
                        $"{{\"execution\":{count},\"subjectTag\":\"{tag}\",\"pii\":\"{body}\"}}"
                    );
                });

                // PATCH endpoint tags inside its own enlisted PostgreSQL unit via IIdempotencyAdmissionAccessor.
                endpoints.MapPatch(
                    "/subjects",
                    async (HttpContext ctx, IIdempotencyAdmissionAccessor accessor, IUnitOfWorkFactory factory) =>
                    {
                        var count = Interlocked.Increment(ref handlerExecutions);
                        var tag = ctx.Request.Headers["X-Subject-Tag"].ToString();

                        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
                        await factory.RunAsync(
                            connection,
                            async (unit, _) =>
                            {
                                await unit.Idempotency.AddTagAsync(accessor.Admission!, tag, ctx.RequestAborted);
                            },
                            ctx.RequestAborted
                        );

                        ctx.Response.StatusCode = StatusCodes.Status200OK;
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.WriteAsync($"{{\"execution\":{count},\"pii\":\"patched-secret\"}}");
                    }
                );
            }
        );

        var userState = app.Services.GetRequiredService<IdempotencyTestApp.TestCurrentUserState>();
        var currentTenant = app.Services.GetRequiredService<ICurrentTenant>();
        var operations = app.Services.GetRequiredService<IIdempotentOperations>();
        var unitOfWorkFactory = app.Services.GetRequiredService<IUnitOfWorkFactory>();
        using var client = IdempotencyTestApp.CreateClient(app);

        // 1. Seed settled HTTP records in tenant A (2 for erased subject, 1 for another subject) and 1 in tenant B,
        //    plus 1 non-HTTP idempotency record sharing subjectTag in tenant A.
        userState.SetAuthenticated(tenantA);

        var postOriginal = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySubjectPost,
            "alice@example.com",
            subjectTag
        );
        var postOriginalBody = await postOriginal.Content.ReadAsStringAsync(AbortToken);
        postOriginal.StatusCode.Should().Be(HttpStatusCode.Created);
        postOriginalBody.Should().Contain("alice@example.com");

        var patchOriginal = await _SendAsync(
            client,
            HttpMethod.Patch,
            "/subjects",
            keySubjectPatch,
            "update-alice",
            subjectTag
        );
        var patchOriginalBody = await patchOriginal.Content.ReadAsStringAsync(AbortToken);
        patchOriginal.StatusCode.Should().Be(HttpStatusCode.OK);
        patchOriginalBody.Should().Contain("patched-secret");

        var otherSubjectOriginal = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySameTenantOther,
            "bob@example.com",
            otherSubjectTag
        );
        var otherSubjectOriginalBody = await otherSubjectOriginal.Content.ReadAsStringAsync(AbortToken);

        using (currentTenant.Change(tenantA))
        {
            var nonHttp = await operations.AdmitAsync(
                nonHttpKey,
                IdempotencyFingerprint.Compute("non-http"),
                cancellationToken: AbortToken
            );
            await operations.AddTagAsync(nonHttp, subjectTag, AbortToken);
            await operations.CompleteAsync(
                nonHttp,
                Encoding.UTF8.GetBytes("{\"receipt\":\"keep\"}"),
                "orders.receipt/v1",
                cancellationToken: AbortToken
            );
        }

        userState.SetAuthenticated(tenantB);
        var otherTenantOriginal = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keyOtherTenant,
            "carol@other-tenant.example",
            subjectTag
        );
        var otherTenantOriginalBody = await otherTenantOriginal.Content.ReadAsStringAsync(AbortToken);

        handlerExecutions.Should().Be(4);

        var goneReplacement = HttpIdempotencyReplacementResponse.FromProblemDetails(
            new ProblemDetails
            {
                Status = StatusCodes.Status410Gone,
                Title = "Gone",
                Detail = "The subject's personal data has been erased.",
            }
        );

        // 2. Roll back an erasure transaction: original settled responses must remain untouched on replay.
        using (currentTenant.Change(tenantA))
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await unitOfWorkFactory.RunAsync(
                connection,
                async (unit, _) =>
                {
                    var scrubbedInRolledBackTx = await unit.Idempotency.ReplaceHttpResponsesByTagAsync(
                        subjectTag,
                        goneReplacement,
                        AbortToken
                    );
                    scrubbedInRolledBackTx.Should().Be(2);

                    await unit.RollbackAsync();
                },
                AbortToken
            );
        }

        userState.SetAuthenticated(tenantA);
        var replayAfterRollback = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySubjectPost,
            "alice@example.com",
            subjectTag
        );
        replayAfterRollback.StatusCode.Should().Be(HttpStatusCode.Created);
        (await replayAfterRollback.Content.ReadAsStringAsync(AbortToken)).Should().Be(postOriginalBody);
        handlerExecutions.Should().Be(4, "replay after rollback must not re-execute the handler");

        // 3. Commit the erasure transaction: matching settled HTTP responses in tenant A are replaced atomically.
        using (currentTenant.Change(tenantA))
        {
            await using var connection = new NpgsqlConnection(fixture.ConnectionString);
            await unitOfWorkFactory.RunAsync(
                connection,
                async (unit, _) =>
                {
                    var scrubbed = await unit.Idempotency.ReplaceHttpResponsesByTagAsync(
                        subjectTag,
                        goneReplacement,
                        AbortToken
                    );
                    scrubbed
                        .Should()
                        .Be(2, "both HTTP responses for the erased subject match, not the non-HTTP record");
                },
                AbortToken
            );
        }

        // 4. Replaying both scrubbed keys returns 410 Gone, omits erased PII, and never re-executes the handler.
        userState.SetAuthenticated(tenantA);
        var postReplayed = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySubjectPost,
            "alice@example.com",
            subjectTag
        );
        var postReplayedBody = await postReplayed.Content.ReadAsStringAsync(AbortToken);
        postReplayed.StatusCode.Should().Be(HttpStatusCode.Gone);
        (postReplayed.Content.Headers.ContentType?.MediaType).Should().Be("application/problem+json");
        postReplayed.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().Equal(["true"]);
        postReplayedBody.Should().NotContain("alice@example.com").And.Contain("erased");

        var patchReplayed = await _SendAsync(
            client,
            HttpMethod.Patch,
            "/subjects",
            keySubjectPatch,
            "update-alice",
            subjectTag
        );
        var patchReplayedBody = await patchReplayed.Content.ReadAsStringAsync(AbortToken);
        patchReplayed.StatusCode.Should().Be(HttpStatusCode.Gone);
        patchReplayed.Headers.GetValues(HttpHeaderNames.IdempotentReplayed).Should().Equal(["true"]);
        patchReplayedBody.Should().NotContain("patched-secret");

        // Reusing the scrubbed key with a different request body still reports fingerprint mismatch (422).
        var conflict = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySubjectPost,
            "different-body",
            subjectTag
        );
        conflict.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);

        // 5. Non-matching record in tenant A, non-HTTP record in tenant A, and same-tag record in tenant B remain intact.
        var otherSubjectReplayed = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keySameTenantOther,
            "bob@example.com",
            otherSubjectTag
        );
        otherSubjectReplayed.StatusCode.Should().Be(HttpStatusCode.Created);
        (await otherSubjectReplayed.Content.ReadAsStringAsync(AbortToken)).Should().Be(otherSubjectOriginalBody);

        using (currentTenant.Change(tenantA))
        {
            var nonHttpResult = await operations.GetResultAsync(nonHttpKey, AbortToken);
            Encoding.UTF8.GetString(nonHttpResult!.Payload.Span).Should().Be("{\"receipt\":\"keep\"}");
        }

        userState.SetAuthenticated(tenantB);
        var otherTenantReplayed = await _SendAsync(
            client,
            HttpMethod.Post,
            "/subjects",
            keyOtherTenant,
            "carol@other-tenant.example",
            subjectTag
        );
        otherTenantReplayed.StatusCode.Should().Be(HttpStatusCode.Created);
        (await otherTenantReplayed.Content.ReadAsStringAsync(AbortToken)).Should().Be(otherTenantOriginalBody);

        handlerExecutions.Should().Be(4, "no handler ran again during any replay or conflict check");
    }

    private static async Task<HttpResponseMessage> _SendAsync(
        HttpClient client,
        HttpMethod method,
        string path,
        string idempotencyKey,
        string body,
        string subjectTag
    )
    {
        using var request = new HttpRequestMessage(method, path)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };
        request.Headers.Add(HttpHeaderNames.IdempotencyKey, idempotencyKey);
        request.Headers.Add("X-Subject-Tag", subjectTag);

        return await client.SendAsync(request, AbortToken);
    }
}
