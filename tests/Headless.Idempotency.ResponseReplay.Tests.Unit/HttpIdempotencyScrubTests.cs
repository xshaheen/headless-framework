// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Headless.Idempotency;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using NSubstitute.ExceptionExtensions;

namespace Tests;

public sealed class HttpIdempotencyScrubTests : IdempotencyMiddlewareTestBase
{
    [Fact]
    public void should_encode_and_decode_replacement_problem_details_response()
    {
        var replacement = HttpIdempotencyReplacementResponse.FromProblemDetails(
            new ProblemDetails
            {
                Status = StatusCodes.Status410Gone,
                Title = "Subject erased",
                Detail = "The cached response was scrubbed after subject erasure.",
            }
        );

        var encoded = replacement.Encode();

        encoded.Contract.Should().Be(IdempotencyResponseSnapshot.Contract);
        var decoded = IdempotencyResponseSnapshot.Decode(encoded.Payload);
        decoded.StatusCode.Should().Be(StatusCodes.Status410Gone);
        decoded.Headers["Content-Type"].Should().Equal(["application/problem+json"]);
        Encoding.UTF8.GetString(decoded.Body.Span).Should().Contain("\"status\":410").And.Contain("Subject erased");
    }

    [Fact]
    public void should_reject_invalid_replacement_status_or_headers()
    {
        var missingStatus = () => HttpIdempotencyReplacementResponse.FromProblemDetails(new ProblemDetails());
        missingStatus.Should().Throw<ArgumentException>();

        var invalidProblemStatus = () =>
            HttpIdempotencyReplacementResponse.FromProblemDetails(new ProblemDetails { Status = 99 });
        invalidProblemStatus.Should().Throw<ArgumentException>();

        var invalidStatus = () => new HttpIdempotencyReplacementResponse { StatusCode = 600 }.Encode();
        invalidStatus.Should().Throw<ArgumentOutOfRangeException>();

        var blankHeader = () =>
            new HttpIdempotencyReplacementResponse
            {
                StatusCode = StatusCodes.Status410Gone,
                Headers = new Dictionary<string, string[]>(StringComparer.Ordinal) { [" "] = ["v"] },
            }.Encode();
        blankHeader.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_persist_context_tags_before_completing_cacheable_response()
    {
        var operations = CreateAdmittingOperations();
        var calls = new List<string>();
        IReadOnlyCollection<string>? recordedTags = null;

        operations
            .AddTagsAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Do<IReadOnlyCollection<string>>(tags =>
                {
                    calls.Add("tag");
                    recordedTags = [.. tags];
                }),
                Arg.Any<CancellationToken>()
            )
            .Returns(ValueTask.CompletedTask);
        operations
            .CompleteAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<string>(),
                Arg.Any<TimeSpan?>(),
                Arg.Any<CancellationToken>()
            )
            .Returns(_ =>
            {
                calls.Add("complete");
                return ValueTask.CompletedTask;
            });

        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k1");

        await middleware.InvokeAsync(context, async ctx =>
        {
            var idem = ctx.GetHttpIdempotencyContext()!;
            idem.AddTag("subject:42");
            idem.AddTags(["subject:42", "resource:order-1"]);
            idem.Tags.Should().Equal(["subject:42", "resource:order-1"]);
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await ctx.Response.WriteAsync("{\"name\":\"Alice\"}");
        });

        calls.Should().Equal(["tag", "complete"], "tags must be persisted before the response is marked settled");
        recordedTags.Should().Equal(["subject:42", "resource:order-1"]);
    }

    [Fact]
    public async Task should_not_complete_response_when_persisting_context_tags_fails()
    {
        var operations = CreateAdmittingOperations();
        operations
            .AddTagsAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            )
            .Throws(new InvalidOperationException("tag store unavailable"));

        var middleware = CreateMiddleware(
            operations: operations,
            options: Monitor(new HttpIdempotencyOptions { OnStoreError = OnStoreErrorBehavior.FailOpen })
        );
        var context = CreateContext(idempotencyKey: "k1");

        await middleware.InvokeAsync(context, async ctx =>
        {
            ctx.GetHttpIdempotencyContext()!.AddTag("subject:42");
            ctx.Response.StatusCode = StatusCodes.Status201Created;
            await ctx.Response.WriteAsync("{\"name\":\"Alice\"}");
        });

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
    public async Task should_not_persist_context_tags_for_non_cacheable_response_or_throwing_handler()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);

        var serverErrorContext = CreateContext(idempotencyKey: "k-500");
        await middleware.InvokeAsync(serverErrorContext, ctx =>
        {
            ctx.GetHttpIdempotencyContext()!.AddTag("subject:42");
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        });

        var throwingContext = CreateContext(idempotencyKey: "k-throw");
        var act = async () => await middleware.InvokeAsync(throwingContext, ctx =>
            {
                ctx.GetHttpIdempotencyContext()!.AddTag("subject:42");
                throw new InvalidOperationException("boom");
            });
        await act.Should().ThrowAsync<InvalidOperationException>();

        await operations
            .DidNotReceive()
            .AddTagsAsync(
                Arg.Any<IdempotentAdmission>(),
                Arg.Any<IReadOnlyCollection<string>>(),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_validate_tags_attached_to_http_context()
    {
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = CreateContext(idempotencyKey: "k-validate");

        await middleware.InvokeAsync(context, ctx =>
        {
            var idem = ctx.GetHttpIdempotencyContext()!;
            var blank = () => idem.AddTag(" ");
            blank.Should().Throw<ArgumentException>();

            var trailingSpace = () => idem.AddTag("subject:42 ");
            trailingSpace.Should().Throw<ArgumentException>();

            var tooLong = () => idem.AddTag(new string('x', 257));
            tooLong.Should().Throw<ArgumentException>();

            for (var i = 0; i < 64; i++)
            {
                idem.AddTag($"t:{i}");
            }

            // Duplicate of an existing tag still succeeds at the cap; a 65th distinct tag throws.
            idem.AddTag("t:0");
            var overflow = () => idem.AddTag("t:64");
            overflow.Should().Throw<ArgumentException>();

            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task should_pass_response_replay_contract_as_expected_contract_when_scrubbing()
    {
        var operations = Substitute.For<IIdempotentOperations>();
        var uowFeature = Substitute.For<IUnitOfWorkIdempotency>();
        var unit = Substitute.For<IUnitOfWork>();
        unit.GetFeature<IUnitOfWorkIdempotency>().Returns(uowFeature);
        unit.GetOrAdd(
                Arg.Any<IUnitOfWorkIdempotency>(),
                Arg.Any<Func<IUnitOfWork, IUnitOfWorkIdempotency, UnitOfWorkIdempotency>>()
            )
            .Returns(call =>
                call.ArgAt<Func<IUnitOfWork, IUnitOfWorkIdempotency, UnitOfWorkIdempotency>>(1)(
                    unit,
                    call.ArgAt<IUnitOfWorkIdempotency>(0)
                )
            );
        var replacement = new HttpIdempotencyReplacementResponse { StatusCode = StatusCodes.Status410Gone };

        operations
            .ReplaceResultAsync(
                "store-key",
                Arg.Any<ReadOnlyMemory<byte>>(),
                IdempotencyResponseSnapshot.Contract,
                IdempotencyResponseSnapshot.Contract,
                AbortToken
            )
            .Returns(ValueTask.FromResult(true));
        operations
            .ReplaceResultsByTagAsync(
                "subject:42",
                Arg.Any<ReadOnlyMemory<byte>>(),
                IdempotencyResponseSnapshot.Contract,
                IdempotencyResponseSnapshot.Contract,
                AbortToken
            )
            .Returns(ValueTask.FromResult(3));
        uowFeature
            .ReplaceResultAsync(
                unit,
                "store-key",
                Arg.Any<ReadOnlyMemory<byte>>(),
                IdempotencyResponseSnapshot.Contract,
                IdempotencyResponseSnapshot.Contract,
                AbortToken
            )
            .Returns(ValueTask.FromResult(true));
        uowFeature
            .ReplaceResultsByTagAsync(
                unit,
                "subject:42",
                Arg.Any<ReadOnlyMemory<byte>>(),
                IdempotencyResponseSnapshot.Contract,
                IdempotencyResponseSnapshot.Contract,
                AbortToken
            )
            .Returns(ValueTask.FromResult(3));

        (await operations.ReplaceHttpResponseAsync("store-key", replacement, AbortToken)).Should().BeTrue();
        (await operations.ReplaceHttpResponsesByTagAsync("subject:42", replacement, AbortToken)).Should().Be(3);
        (await unit.Idempotency.ReplaceHttpResponseAsync("store-key", replacement, AbortToken)).Should().BeTrue();
        (await unit.Idempotency.ReplaceHttpResponsesByTagAsync("subject:42", replacement, AbortToken)).Should().Be(3);
    }
}
