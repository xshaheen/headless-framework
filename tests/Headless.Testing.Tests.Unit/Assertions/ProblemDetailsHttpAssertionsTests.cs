// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Assertions;

public sealed class ProblemDetailsHttpAssertionsTests : TestBase
{
    private const string _ProblemJson = "application/problem+json";

    private const string _ValidationBody = """
        {"type":"https://tools.ietf.org/html/rfc4918#section-11.2","title":"validation-problem","status":422,"errors":{"name":[{"code":"g:required","description":"'Name' must not be empty."}],"address.street":[{"code":"g:maximum_length","description":"Too long."}]}}
        """;

    private const string _ConflictBody = """
        {"status":409,"title":"conflict-request","errors":[{"code":"orders:already_shipped","description":"Shipped."},{"code":"orders:locked","description":"Locked."}]}
        """;

    private const string _SingleErrorBody = """
        {"status":403,"title":"forbidden","error":{"code":"g:tenant_required","description":"No tenant."}}
        """;

    [Fact]
    public async Task should_pass_when_the_code_is_on_the_named_field()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            "g:required",
            "name",
            AbortToken
        );
    }

    [Fact]
    public async Task should_match_a_nested_field_path_exactly()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            "g:maximum_length",
            "address.street",
            AbortToken
        );
    }

    [Fact]
    public async Task should_fail_and_quote_the_body_when_the_code_is_not_on_the_named_field()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody);

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required", "email");

        failure.Should().Contain("\"email\"").And.Contain("g:required");
        failure.Should().Contain("name: [g:required]", "the message lists the field errors the body does carry");
        failure.Should().Contain(_ValidationBody.Trim(), "the message quotes the body");
    }

    [Fact]
    public async Task should_fail_when_the_field_differs_only_in_case()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody);

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required", "Name");

        failure.Should().Contain("\"Name\"");
    }

    [Fact]
    public async Task should_fail_when_a_field_is_named_but_the_body_has_only_a_single_error()
    {
        using var response = _Response(HttpStatusCode.Forbidden, _SingleErrorBody);

        var failure = await _Fails(response, HttpStatusCode.Forbidden, "g:tenant_required", "tenant");

        failure.Should().Contain("\"tenant\"").And.Contain("(no field): [g:tenant_required]");
    }

    [Fact]
    public async Task should_fail_naming_the_content_type_when_the_body_is_plain_json()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody, "application/json");

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required", "name");

        failure.Should().Contain("\"application/json\"").And.Contain(_ProblemJson);
        failure.Should().Contain(_ValidationBody.Trim());
    }

    [Fact]
    public async Task should_fail_when_the_response_has_no_content_type()
    {
        using var response = new HttpResponseMessage(HttpStatusCode.UnprocessableEntity);

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required");

        failure.Should().Contain("no content type");
    }

    [Fact]
    public async Task should_fail_naming_both_statuses_when_the_status_differs()
    {
        using var response = _Response(HttpStatusCode.BadRequest, _ValidationBody);

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required", "name");

        failure.Should().Contain("a 422 ").And.Contain("answered 400 BadRequest");
        failure.Should().Contain(_ValidationBody.Trim());
    }

    [Fact]
    public async Task should_pass_when_the_code_is_in_a_conflict_error_list()
    {
        using var response = _Response(HttpStatusCode.Conflict, _ConflictBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.Conflict,
            "orders:locked",
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_pass_when_the_code_is_the_single_error()
    {
        using var response = _Response(HttpStatusCode.Forbidden, _SingleErrorBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.Forbidden,
            "g:tenant_required",
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_pass_when_no_field_is_named_and_the_code_is_a_field_error()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, _ValidationBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.UnprocessableEntity,
            "g:maximum_length",
            cancellationToken: AbortToken
        );
    }

    [Fact]
    public async Task should_fail_listing_the_codes_found_when_the_code_is_absent()
    {
        using var response = _Response(HttpStatusCode.Conflict, _ConflictBody);

        var failure = await _Fails(response, HttpStatusCode.Conflict, "orders:cancelled");

        failure.Should().Contain("orders:cancelled").And.Contain("(no field): [orders:already_shipped, orders:locked]");
    }

    [Fact]
    public async Task should_fail_when_the_problem_body_carries_no_error()
    {
        using var response = _Response(HttpStatusCode.BadRequest, """{"status":400,"title":"bad-request"}""");

        var failure = await _Fails(response, HttpStatusCode.BadRequest, "g:bad_request");

        failure.Should().Contain("carries no error code");
    }

    [Fact]
    public async Task should_fail_when_the_problem_body_is_not_a_json_object()
    {
        using var response = _Response(HttpStatusCode.UnprocessableEntity, "not json");

        var failure = await _Fails(response, HttpStatusCode.UnprocessableEntity, "g:required");

        failure.Should().Contain("not a JSON object").And.Contain("not json");
    }

    [Fact]
    public async Task should_name_the_request_in_the_failure()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "http://localhost/orders");
        using var response = _Response(HttpStatusCode.Conflict, _ConflictBody);
        response.RequestMessage = request;

        var failure = await _Fails(response, HttpStatusCode.Conflict, "orders:cancelled");

        failure.Should().Contain("POST http://localhost/orders");
    }

    [Fact]
    public async Task should_leave_the_body_readable_after_a_pass()
    {
        using var response = _Response(HttpStatusCode.Conflict, _ConflictBody);

        await ProblemDetailsHttpAssertions.ShouldBeProblemAsync(
            response,
            HttpStatusCode.Conflict,
            "orders:locked",
            cancellationToken: AbortToken
        );

        var body = await response.Content.ReadAsStringAsync(AbortToken);
        body.Should().Be(_ConflictBody);
    }

    private static async Task<string> _Fails(
        HttpResponseMessage response,
        HttpStatusCode statusCode,
        string errorCode,
        string? field = null
    )
    {
        var act = () =>
            ProblemDetailsHttpAssertions.ShouldBeProblemAsync(response, statusCode, errorCode, field, AbortToken);

        var failure = await act.Should().ThrowAsync<Exception>();

        return failure.Which.Message;
    }

    private static HttpResponseMessage _Response(HttpStatusCode status, string body, string mediaType = _ProblemJson)
    {
        var content = new StringContent(body, Encoding.UTF8);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);

        return new HttpResponseMessage(status) { Content = content };
    }
}
