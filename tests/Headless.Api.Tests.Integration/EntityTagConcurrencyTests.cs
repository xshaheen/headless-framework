// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Headless;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Api.ServiceDefaults;
using Headless.Checks;
using Headless.Context;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Tests;

public sealed class EntityTagConcurrencyTests : TestBase
{
    [Fact]
    public async Task should_apply_entity_tag_concurrency_through_the_minimal_api_pipeline()
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var getResponse = await client.GetAsync("/orders/42", AbortToken);
        using var missingResponse = await client.PutAsync("/orders/42", content: null, AbortToken);
        using var invalidRequest = new HttpRequestMessage(HttpMethod.Put, "/orders/42");
        invalidRequest.Headers.TryAddWithoutValidation("If-Match", "W/\"version-42\"");
        using var invalidResponse = await client.SendAsync(invalidRequest, AbortToken);
        using var validRequest = new HttpRequestMessage(HttpMethod.Put, "/orders/42");
        validRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var validResponse = await client.SendAsync(validRequest, AbortToken);

        getResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        getResponse.Headers.ETag!.Tag.Should().Be("\"version-42\"");
        (await getResponse.Content.ReadAsStringAsync(AbortToken)).Should().NotContain("entityTag");
        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        invalidResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validResponse.Content.ReadAsStringAsync(AbortToken)).Should().Contain("version-42");
    }

    // The same routes exist as Minimal API endpoints at the root and as MVC actions under /mvc, because the writer,
    // the exception mapping, and the If-Match validator they reach are shared code each side must exercise.
    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_send_the_entity_tag_of_the_value_an_envelope_wraps(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var taggedResponse = await client.GetAsync($"{prefix}/envelopes/tagged/42", AbortToken);
        using var untaggedResponse = await client.GetAsync($"{prefix}/envelopes/untagged", AbortToken);

        taggedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        taggedResponse.Headers.ETag!.Tag.Should().Be("\"version-42\"");
        untaggedResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        untaggedResponse.Headers.ETag.Should().BeNull();
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_428_when_a_handler_requires_an_if_match_tag_the_request_did_not_send(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.PutAsync($"{prefix}/versioned/42", content: null, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionRequired);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionRequired);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(GeneralErrors.Codes.IfMatchRequired);
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_accept_if_none_match_any_as_create_only_only_where_the_endpoint_allows_it(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var createOnlyRequest = _IfNoneMatch($"{prefix}/create-only/42", "*");
        using var createOnlyResponse = await client.SendAsync(createOnlyRequest, AbortToken);
        using var notAllowedRequest = _IfNoneMatch($"{prefix}/orders/42", "*");
        using var notAllowedResponse = await client.SendAsync(notAllowedRequest, AbortToken);
        using var concreteTagRequest = _IfNoneMatch($"{prefix}/create-only/42", "\"version-42\"");
        using var concreteTagResponse = await client.SendAsync(concreteTagRequest, AbortToken);
        using var updateRequest = _IfNoneMatch($"{prefix}/create-only/42", "*");
        updateRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var bothHeadersResponse = await client.SendAsync(updateRequest, AbortToken);
        using var missingResponse = await client.PutAsync($"{prefix}/create-only/42", content: null, AbortToken);

        createOnlyResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await createOnlyResponse.Content.ReadAsStringAsync(AbortToken)).Should().Be("created");
        notAllowedResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(notAllowedResponse)).Should().Be(GeneralErrors.Codes.IfMatchRequired);
        concreteTagResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ErrorCodeAsync(concreteTagResponse)).Should().Be(GeneralErrors.Codes.IfNoneMatchInvalid);
        bothHeadersResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ErrorCodeAsync(bothHeadersResponse)).Should().Be(GeneralErrors.Codes.IfNoneMatchInvalid);
        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_412_when_a_create_only_write_finds_the_resource_already_exists(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = _IfNoneMatch($"{prefix}/create-only-existing/42", "*");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionFailed);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionFailed);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(CommonErrorCodes.PreconditionFailed);
        body.GetRawText().Should().NotContain("already exists", "the text given to ToException is for the logs");
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_412_when_a_write_fails_on_a_stale_if_match_tag(string prefix)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/stale/42");
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionFailed);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionFailed);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(CommonErrorCodes.PreconditionFailed);
    }

    // EF Core's real exception types, in the shape each provider gives a deadlock: Npgsql's is a lost concurrency check,
    // SQL Server's is a failed save. The tag was accepted and may still be current, so neither is a 412.
    [Theory]
    [InlineData("", "postgresql")]
    [InlineData("", "sqlserver")]
    [InlineData(_MvcPrefix, "postgresql")]
    [InlineData(_MvcPrefix, "sqlserver")]
    public async Task should_answer_409_when_a_write_that_sent_an_accepted_if_match_tag_deadlocks(
        string prefix,
        string provider
    )
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/deadlocked/{provider}");
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _FirstErrorCodeAsync(response)).Should().Be(GeneralErrors.Codes.ConcurrencyFailure);
    }

    // An error handler path with CreateScopeForErrors runs the exception handler in a fresh service scope, whose
    // IIfMatchContext never saw the request's tag, so the accepted precondition must reach the handler another way.
    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_412_on_a_stale_if_match_tag_when_errors_run_in_a_fresh_scope(string prefix)
    {
        await using var app = await _CreateAppWithErrorScopeAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/stale/42");
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionFailed);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionFailed);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(CommonErrorCodes.PreconditionFailed);
    }

    // Only a tag the If-Match check accepted makes the failure a precondition; a header the endpoint never required
    // guarded nothing, so the write is still a plain conflict.
    [Theory]
    [InlineData("", false)]
    [InlineData("", true)]
    [InlineData(_MvcPrefix, false)]
    [InlineData(_MvcPrefix, true)]
    public async Task should_answer_409_when_a_write_that_requires_no_if_match_fails_on_concurrency(
        string prefix,
        bool sendIfMatch
    )
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/unguarded-stale/42");
        if (sendIfMatch)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        }

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _FirstErrorCodeAsync(response)).Should().Be(GeneralErrors.Codes.ConcurrencyFailure);
    }

    [Theory]
    [InlineData("", "g:setting_version_mismatch")]
    [InlineData("", "g:feature_version_mismatch")]
    [InlineData("", "g:permission_version_mismatch")]
    [InlineData(_MvcPrefix, "g:setting_version_mismatch")]
    [InlineData(_MvcPrefix, "g:feature_version_mismatch")]
    [InlineData(_MvcPrefix, "g:permission_version_mismatch")]
    public async Task should_answer_412_when_a_versioned_write_throws_version_mismatch_on_a_stale_if_match_tag(
        string prefix,
        string moduleCode
    )
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/stale-version/{moduleCode}");
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionFailed);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionFailed);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(CommonErrorCodes.PreconditionFailed);
    }

    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_answer_412_on_version_mismatch_when_errors_run_in_a_fresh_scope(string prefix)
    {
        await using var app = await _CreateAppWithErrorScopeAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(
            HttpMethod.Put,
            $"{prefix}/stale-version/g:setting_version_mismatch"
        );
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.PreconditionFailed);
        var body = await _JsonAsync(response);
        body.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.PreconditionFailed);
        body.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.PreconditionFailed);
        body.GetProperty("error").GetProperty("code").GetString().Should().Be(CommonErrorCodes.PreconditionFailed);
    }

    [Theory]
    [InlineData("", "g:setting_version_mismatch", false)]
    [InlineData("", "g:setting_version_mismatch", true)]
    [InlineData("", "g:feature_version_mismatch", false)]
    [InlineData("", "g:permission_version_mismatch", false)]
    [InlineData(_MvcPrefix, "g:setting_version_mismatch", false)]
    [InlineData(_MvcPrefix, "g:setting_version_mismatch", true)]
    [InlineData(_MvcPrefix, "g:feature_version_mismatch", false)]
    [InlineData(_MvcPrefix, "g:permission_version_mismatch", false)]
    public async Task should_answer_409_with_module_code_when_an_unguarded_write_throws_version_mismatch(
        string prefix,
        string moduleCode,
        bool sendIfMatch
    )
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/unguarded-stale-version/{moduleCode}");
        if (sendIfMatch)
        {
            request.Headers.TryAddWithoutValidation("If-Match", "\"version-41\"");
        }

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _FirstErrorCodeAsync(response)).Should().Be(moduleCode);
    }

    // RequireIfMatchAttribute means the same thing however it reaches a Minimal API endpoint.
    [Theory]
    [InlineData("/orders/42")]
    [InlineData("/metadata-only/42")]
    [InlineData("/handler-attribute/42")]
    [InlineData("/guarded/42")]
    [InlineData("/guarded/filtered/42")]
    public async Task should_enforce_if_match_however_a_minimal_api_endpoint_carries_the_requirement(string path)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var missingResponse = await client.PutAsync(path, content: null, AbortToken);
        using var validRequest = new HttpRequestMessage(HttpMethod.Put, path);
        validRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var validResponse = await client.SendAsync(validRequest, AbortToken);

        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(missingResponse)).Should().Be(GeneralErrors.Codes.IfMatchRequired);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validResponse.Content.ReadAsStringAsync(AbortToken)).Should().Contain("version-42");
    }

    [Fact]
    public async Task should_check_if_match_once_when_require_if_match_meets_group_metadata()
    {
        var checks = 0;
        await using var app = await _CreateAppAsync(configure: options =>
            options.IfMatchValidator = _ =>
            {
                Interlocked.Increment(ref checks);
                return true;
            }
        );
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = new HttpRequestMessage(HttpMethod.Put, "/guarded/filtered/42");
        request.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        checks.Should().Be(1);
    }

    // ASP.NET Core builds the action descriptor's metadata itself, so only a real host proves the action's attribute
    // outranks its controller's, and a controller attribute outranks a blanket MapControllers() convention.
    [Theory]
    [InlineData("etag-mvc-strict/create-only", false, HttpStatusCode.OK)]
    [InlineData("etag-mvc-strict/inherited", false, HttpStatusCode.PreconditionRequired)]
    [InlineData("etag-mvc-create-only/strict", false, HttpStatusCode.PreconditionRequired)]
    [InlineData("etag-mvc-create-only/inherited", false, HttpStatusCode.OK)]
    [InlineData("etag-mvc-create-only/inherited", true, HttpStatusCode.OK)]
    [InlineData(_MvcPrefix + "/versioned/42", true, HttpStatusCode.PreconditionRequired)]
    public async Task should_let_the_most_specific_if_match_requirement_decide_on_mvc_actions(
        string path,
        bool blanketConvention,
        HttpStatusCode expected
    )
    {
        await using var app = await _CreateAppAsync(blanketConvention);
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var request = _IfNoneMatch($"/{path.TrimStart('/')}", "*");
        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(expected);
    }

    // The filters write their problems through IProblemDetailsCreator, so an app that registers only the entity-tag
    // profiles must still answer a broken precondition with the body the full setup writes, never a 500 for the
    // missing service.
    [Theory]
    [InlineData("")]
    [InlineData(_MvcPrefix)]
    public async Task should_read_the_uint32_version_of_an_if_match_tag_and_answer_400_for_a_non_numeric_one(
        string prefix
    )
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var validRequest = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/uint-version/42");
        validRequest.Headers.TryAddWithoutValidation("If-Match", EntityTag.FromUInt32(42).HeaderValue);
        using var validResponse = await client.SendAsync(validRequest, AbortToken);
        using var invalidRequest = new HttpRequestMessage(HttpMethod.Put, $"{prefix}/uint-version/42");
        invalidRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var invalidResponse = await client.SendAsync(invalidRequest, AbortToken);
        using var missingResponse = await client.PutAsync($"{prefix}/uint-version/42", content: null, AbortToken);

        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validResponse.Content.ReadAsStringAsync(AbortToken)).Should().Be("42");
        invalidResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var invalid = await _JsonAsync(invalidResponse);
        invalid.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.BadRequest);
        invalid.GetProperty("error").GetProperty("code").GetString().Should().Be(GeneralErrors.Codes.IfMatchInvalid);
        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        (await _ErrorCodeAsync(missingResponse)).Should().Be(GeneralErrors.Codes.IfMatchRequired);
    }

    // A non-numeric tag must get the body an IfMatchValidator rejection writes before the handler runs, so an app
    // answers it the same way whether or not it configures the validator.
    [Fact]
    public async Task should_answer_a_non_numeric_uint32_version_as_an_if_match_validator_rejection_does()
    {
        await using var app = await _CreateAppAsync();
        await using var validatingApp = await _CreateAppAsync(configure: static options =>
            options.IfMatchValidator = static tag => tag.TryGetUInt32(out _)
        );
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var validatingClient = new HttpClient { BaseAddress = new Uri(validatingApp.Urls.Single()) };

        using var thrownRequest = new HttpRequestMessage(HttpMethod.Put, "/uint-version/42");
        thrownRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var thrownResponse = await client.SendAsync(thrownRequest, AbortToken);
        using var rejectedRequest = new HttpRequestMessage(HttpMethod.Put, "/uint-version/42");
        rejectedRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var rejectedResponse = await validatingClient.SendAsync(rejectedRequest, AbortToken);

        thrownResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        rejectedResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var thrown = await _JsonAsync(thrownResponse);
        var rejected = await _JsonAsync(rejectedResponse);
        _PropertyNames(thrown).Should().Equal(_PropertyNames(rejected));
        thrown.GetProperty("detail").GetString().Should().Be(rejected.GetProperty("detail").GetString());
        thrown
            .GetProperty("error")
            .GetProperty("code")
            .GetString()
            .Should()
            .Be(rejected.GetProperty("error").GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("/orders/42")]
    [InlineData("/metadata-only/42")]
    [InlineData(_MvcPrefix + "/orders/42")]
    public async Task should_answer_a_broken_if_match_as_the_full_setup_does_when_only_the_entity_tag_setup_is_registered(
        string path
    )
    {
        await using var app = await _CreateEntityTagOnlyAppAsync();
        await using var fullApp = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };
        using var fullClient = new HttpClient { BaseAddress = new Uri(fullApp.Urls.Single()) };

        using var missingResponse = await client.PutAsync(path, content: null, AbortToken);
        using var fullMissingResponse = await fullClient.PutAsync(path, content: null, AbortToken);
        using var invalidRequest = new HttpRequestMessage(HttpMethod.Put, path);
        invalidRequest.Headers.TryAddWithoutValidation("If-Match", "W/\"version-42\"");
        using var invalidResponse = await client.SendAsync(invalidRequest, AbortToken);
        using var validRequest = new HttpRequestMessage(HttpMethod.Put, path);
        validRequest.Headers.TryAddWithoutValidation("If-Match", "\"version-42\"");
        using var validResponse = await client.SendAsync(validRequest, AbortToken);

        missingResponse.StatusCode.Should().Be(HttpStatusCode.PreconditionRequired);
        var missing = await _JsonAsync(missingResponse);
        var fullMissing = await _JsonAsync(fullMissingResponse);
        missing.GetProperty("error").GetProperty("code").GetString().Should().Be(GeneralErrors.Codes.IfMatchRequired);
        _PropertyNames(missing).Should().Equal(_PropertyNames(fullMissing));
        invalidResponse.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await _ErrorCodeAsync(invalidResponse)).Should().Be(GeneralErrors.Codes.IfMatchInvalid);
        validResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        (await validResponse.Content.ReadAsStringAsync(AbortToken)).Should().Contain("version-42");
    }

    private static HttpRequestMessage _IfNoneMatch(string path, string value)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, path);
        request.Headers.TryAddWithoutValidation("If-None-Match", value);
        return request;
    }

    private async Task<string?> _ErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        return body.RootElement.GetProperty("error").GetProperty("code").GetString();
    }

    private async Task<JsonElement> _JsonAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        return body.RootElement.Clone();
    }

    private static List<string> _PropertyNames(JsonElement element) =>
        [.. element.EnumerateObject().Select(property => property.Name).Order(StringComparer.Ordinal)];

    private async Task<string?> _FirstErrorCodeAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(AbortToken));
        return body.RootElement.GetProperty("errors")[0].GetProperty("code").GetString();
    }

    [Theory]
    [InlineData("/tagged-group/orders/42", "\"version-42\"")]
    [InlineData("/tagged-group/orders/42/twice", "\"version-42\"")]
    [InlineData("/tagged-group/names", null)]
    public async Task should_write_the_entity_tag_once_for_every_tagged_result_of_a_group(string path, string? expected)
    {
        await using var app = await _CreateAppAsync();
        using var client = new HttpClient { BaseAddress = new Uri(app.Urls.Single()) };

        using var response = await client.GetAsync(path, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (response.Headers.TryGetValues("ETag", out var values) ? values : [])
            .Should()
            .Equal(expected is null ? [] : [expected]);
    }

    private async Task<WebApplication> _CreateAppAsync(
        bool blanketConvention = false,
        Action<EntityTagConcurrencyOptions>? configure = null
    )
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHttpContextAccessor();
        builder.Services.TryAddSingleton(TimeProvider.System);
        builder.Services.TryAddSingleton<IBuildInformationAccessor, BuildInformationAccessor>();
        builder.Services.AddHeadlessProblemDetails();
        _ = configure is null
            ? builder.Services.AddHeadlessMinimalApiEntityTagConcurrency()
            : builder.Services.AddHeadlessMinimalApiEntityTagConcurrency(configure);
        builder.Services.AddHeadlessMvcEntityTagConcurrency();
        builder.Services.AddControllers().AddApplicationPart(typeof(EntityTagConcurrencyController).Assembly);

        var app = builder.Build();
        app.UseExceptionHandler();
        var controllers = app.MapControllers();
        if (blanketConvention)
        {
            _ = controllers.WithMetadata(new RequireIfMatchAttribute());
        }

        app.MapGet("/orders/{id}", (string id) =>
                TypedResults.Ok(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")))
            )
            .WithEntityTag();
        app.MapPut("/orders/{id}", (string id, IIfMatchContext ifMatch) =>
                TypedResults.Ok(new { Id = id, ETag = ifMatch.EntityTag!.OpaqueValue })
            )
            .RequireIfMatch();
        app.MapGet("/envelopes/tagged/{id}", (string id) =>
                TypedResults.Ok(
                    new DataEnvelope<EntityTaggedOrder>(
                        new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}"))
                    )
                )
            )
            .WithEntityTag();
        app.MapGet("/envelopes/untagged", () => TypedResults.Ok(new DataEnvelope<string>("untagged"))).WithEntityTag();
        var tagged = app.MapGroup("/tagged-group").WithEntityTag();
        tagged.MapGet("/orders/{id}", (string id) =>
            TypedResults.Ok(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")))
        );
        tagged
            .MapGet("/orders/{id}/twice", (string id) =>
                TypedResults.Ok(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")))
            )
            .WithEntityTag();
        tagged.MapGet("/names", () => TypedResults.Ok("untagged"));
        app.MapPut("/versioned/{id}", (string id, IIfMatchContext ifMatch) =>
            ifMatch.GetRequiredEntityTag().OpaqueValue
        );
        app.MapPut("/uint-version/42", (IIfMatchContext ifMatch) =>
                ifMatch.GetRequiredUInt32().ToString(CultureInfo.InvariantCulture)
            )
            .RequireIfMatch();
        app.MapPut("/create-only/{id}", (string id, IIfMatchContext ifMatch) =>
                ifMatch.IsCreateOnly ? "created" : ifMatch.GetRequiredEntityTag().OpaqueValue
            )
            .RequireIfMatch(allowCreateOnly: true);
        app.MapPut("/create-only-existing/{id}", (string id, IIfMatchContext ifMatch) =>
                ifMatch.IsCreateOnly
                    ? throw Error.PreconditionFailed().ToException(message: $"Order {id} already exists.")
                    : ifMatch.GetRequiredEntityTag().OpaqueValue
            )
            .RequireIfMatch(allowCreateOnly: true);

        app.MapPut("/stale/42", () => _ThrowStaleWrite()).RequireIfMatch();
        app.MapPut("/unguarded-stale/42", () => _ThrowStaleWrite());
        app.MapPut("/deadlocked/{provider}", (string provider) => _ThrowDeadlock(provider)).RequireIfMatch();
        app.MapPut("/stale-version/{code}", (string code) => _ThrowVersionMismatch(code)).RequireIfMatch();
        app.MapPut("/unguarded-stale-version/{code}", (string code) => _ThrowVersionMismatch(code));

        // Each handler answers even when nothing checked the precondition, so only the check can produce the 428.
        app.MapPut("/metadata-only/42", (IIfMatchContext ifMatch) => _Version(ifMatch))
            .WithMetadata(new RequireIfMatchAttribute());
        app.MapPut("/handler-attribute/42", [RequireIfMatch] (IIfMatchContext ifMatch) => _Version(ifMatch));
        var guarded = app.MapGroup("/guarded").WithMetadata(new RequireIfMatchAttribute());
        guarded.MapPut("/42", (IIfMatchContext ifMatch) => _Version(ifMatch));
        guarded.MapPut("/filtered/42", (IIfMatchContext ifMatch) => _Version(ifMatch)).RequireIfMatch();

        await app.StartAsync(AbortToken);
        return app;
    }

    // Only the entity-tag profiles: no problem-details setup and no exception handler.
    private async Task<WebApplication> _CreateEntityTagOnlyAppAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();
        builder.Services.AddHeadlessMvcEntityTagConcurrency();
        builder.Services.AddControllers().AddApplicationPart(typeof(EntityTagConcurrencyController).Assembly);

        var app = builder.Build();
        app.MapControllers();
        app.MapPut("/orders/{id}", (string id, IIfMatchContext ifMatch) =>
                TypedResults.Ok(new { Id = id, ETag = ifMatch.EntityTag!.OpaqueValue })
            )
            .RequireIfMatch();
        app.MapPut("/metadata-only/42", (IIfMatchContext ifMatch) => _Version(ifMatch))
            .WithMetadata(new RequireIfMatchAttribute());

        await app.StartAsync(AbortToken);
        return app;
    }

    // The full Headless host with an error handler path, the setup whose exception handler runs in a new scope.
    private async Task<WebApplication> _CreateAppWithErrorScopeAsync()
    {
        var builder = WebApplication.CreateBuilder(
            new WebApplicationOptions { EnvironmentName = EnvironmentNames.Test }
        );
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.AddHeadless(configureServices: options =>
        {
            options.Validation.ValidateServiceProviderOnStartup = false;
            options.OpenTelemetry.Enabled = false;
        });
        builder.Services.AddAuthentication();
        builder.Services.AddHeadlessMinimalApiEntityTagConcurrency();
        builder.Services.AddHeadlessMvcEntityTagConcurrency();
        builder.Services.AddControllers().AddApplicationPart(typeof(EntityTagConcurrencyController).Assembly);

        var app = builder.Build();
        app.UseHeadless(options =>
        {
            options.UseHttpsRedirection = false;
            options.UseHsts = false;
            options.ExceptionHandlerPath = _ErrorPagePath;
            options.CreateScopeForErrors = true;
        });

        app.MapHeadlessEndpoints();
        app.MapControllers();
        app.MapPut("/stale/42", () => _ThrowStaleWrite()).RequireIfMatch();
        app.MapPut("/stale-version/{code}", (string code) => _ThrowVersionMismatch(code)).RequireIfMatch();
        // Answers only if the exception handler declined the error, so a fall-through shows as a 500 page, not a 412.
        app.Map(_ErrorPagePath, () => Results.Content("error page", "text/plain"));

        await app.StartAsync(AbortToken);
        return app;
    }

    private static string _Version(IIfMatchContext ifMatch) => ifMatch.EntityTag?.OpaqueValue ?? "unchecked";

    private const string _ErrorPagePath = "/error";

    private static string _ThrowStaleWrite() => throw new DbUpdateConcurrencyException("The order changed.");

    private static string _ThrowDeadlock(string provider) => throw CreateDeadlock(provider);

    internal static Exception CreateDeadlock(string provider) =>
        provider switch
        {
            "postgresql" => new DbUpdateConcurrencyException("The save failed.", new PostgreSqlDeadlock()),
            "sqlserver" => new DbUpdateException(
                "The save failed.",
                new Microsoft.Data.SqlClient.SqlException(number: 1205)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(provider), provider, message: null),
        };

    private sealed class PostgreSqlDeadlock() : DbException("deadlock detected")
    {
        public override string SqlState => "40P01";
    }

    private static string _ThrowVersionMismatch(string code) =>
        throw new VersionMismatchException(Error.Conflict(code, "The group changed."));

    private const string _MvcPrefix = "/" + EntityTagConcurrencyController.RoutePrefix;
}

public sealed record EntityTaggedOrder(string Id, EntityTag Tag) : IHasEntityTag
{
    public EntityTag GetEntityTag() => Tag;
}

/// <summary>The MVC counterparts of the Minimal API endpoints <see cref="EntityTagConcurrencyTests"/> maps.</summary>
[ApiController]
[Route(RoutePrefix)]
public sealed class EntityTagConcurrencyController : ControllerBase
{
    public const string RoutePrefix = "etag-mvc";

    // The writes take the literal id the tests send: the action never reads it, and an unread route parameter is an
    // analyzer finding.

    [HttpPut("orders/42")]
    [RequireIfMatch]
    public string Update([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpPut("uint-version/42")]
    [RequireIfMatch]
    public string UpdateUInt32Version([FromServices] IIfMatchContext ifMatch) =>
        ifMatch.GetRequiredUInt32().ToString(CultureInfo.InvariantCulture);

    [HttpGet("envelopes/tagged/{id}")]
    public DataEnvelope<EntityTaggedOrder> GetTagged(string id) =>
        new(new EntityTaggedOrder(id, EntityTag.CreateStrong($"version-{id}")));

    [HttpGet("envelopes/untagged")]
    public DataEnvelope<string> ReadUntagged() => new("untagged");

    [HttpPut("versioned/42")]
    public string UpdateVersioned([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpPut("stale/42")]
    [RequireIfMatch]
    public string UpdateStale() => throw new DbUpdateConcurrencyException("The order changed.");

    [HttpPut("unguarded-stale/42")]
    public string UpdateUnguardedStale() => throw new DbUpdateConcurrencyException("The order changed.");

    [HttpPut("deadlocked/{provider}")]
    [RequireIfMatch]
    public string UpdateDeadlocked(string provider) => throw EntityTagConcurrencyTests.CreateDeadlock(provider);

    [HttpPut("stale-version/{code}")]
    [RequireIfMatch]
    public string UpdateStaleVersion(string code) =>
        throw new VersionMismatchException(Error.Conflict(code, "The group changed."));

    [HttpPut("unguarded-stale-version/{code}")]
    public string UpdateUnguardedStaleVersion(string code) =>
        throw new VersionMismatchException(Error.Conflict(code, "The group changed."));

    [HttpPut("create-only/42")]
    [RequireIfMatch(AllowCreateOnly = true)]
    public string CreateOrUpdate([FromServices] IIfMatchContext ifMatch) =>
        ifMatch.IsCreateOnly ? "created" : ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpPut("create-only-existing/42")]
    [RequireIfMatch(AllowCreateOnly = true)]
    public string CreateExisting([FromServices] IIfMatchContext ifMatch) =>
        ifMatch.IsCreateOnly
            ? throw Error.PreconditionFailed().ToException(message: "Order 42 already exists.")
            : ifMatch.GetRequiredEntityTag().OpaqueValue;
}

/// <summary>A strict controller attribute that one action relaxes to create-only.</summary>
[ApiController]
[Route("etag-mvc-strict")]
[RequireIfMatch]
public sealed class StrictIfMatchController : ControllerBase
{
    [HttpPut("create-only")]
    [RequireIfMatch(AllowCreateOnly = true)]
    public string CreateOnly([FromServices] IIfMatchContext ifMatch) => ifMatch.IsCreateOnly ? "created" : "updated";

    [HttpPut("inherited")]
    public string Inherited([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;
}

/// <summary>A create-only controller attribute that one action tightens back to If-Match only.</summary>
[ApiController]
[Route("etag-mvc-create-only")]
[RequireIfMatch(AllowCreateOnly = true)]
public sealed class CreateOnlyIfMatchController : ControllerBase
{
    [HttpPut("strict")]
    [RequireIfMatch]
    public string Strict([FromServices] IIfMatchContext ifMatch) => ifMatch.GetRequiredEntityTag().OpaqueValue;

    [HttpPut("inherited")]
    public string Inherited([FromServices] IIfMatchContext ifMatch) => ifMatch.IsCreateOnly ? "created" : "updated";
}
