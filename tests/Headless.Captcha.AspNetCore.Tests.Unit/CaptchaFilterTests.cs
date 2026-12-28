// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using System.Text.Json;
using Headless.Api;
using Headless.Captcha;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

/// <summary>The CAPTCHA filters on Minimal API endpoints, route groups, and MVC controllers.</summary>
public sealed class CaptchaFilterTests : TestBase
{
    private const string _Token = "XXXX.DUMMY.TOKEN.XXXX";
    private const string _HeaderName = CaptchaAspNetCoreOptions.DefaultHeaderName;

    private readonly CaptchaTestHost _host = new();

    #region Minimal API

    [Fact]
    public async Task minimal_endpoint_with_valid_header_token_runs_handler()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login", token: _Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("ok");
        _host.DefaultRequests.Should().ContainSingle().Which.Response.Should().Be(_Token);
    }

    [Fact]
    public async Task minimal_endpoint_refuses_missing_token_before_binding_malformed_json()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", (CaptchaJsonBody body) => body.Name).RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var request = _Post("/login", content: new StringContent("{bad", Encoding.UTF8, "application/json"));
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task route_group_requires_token_for_every_endpoint_and_skip_wins()
    {
        await using var app = await _host.StartAsync(
            a =>
            {
                var group = a.MapGroup("/auth").RequireCaptcha();
                group.MapPost("/login", (CaptchaJsonBody body) => body.Name);
                group.MapPost("/public", () => "public").SkipCaptcha();

                var skipped = a.MapGroup("/skipped").SkipCaptcha();
                skipped.MapPost("/inner", () => "inner").RequireCaptcha();
            },
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var missing = await _SendAsync(
            client,
            "/auth/login",
            content: new StringContent("{bad", Encoding.UTF8, "application/json")
        );
        await _AssertProblemAsync(missing, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        using var valid = await _SendAsync(client, "/auth/login", token: _Token, content: _Json("{\"name\":\"a\"}"));
        valid.StatusCode.Should().Be(HttpStatusCode.OK);

        using var skippedEndpoint = await _SendAsync(client, "/auth/public");
        skippedEndpoint.StatusCode.Should().Be(HttpStatusCode.OK);

        using var skippedGroup = await _SendAsync(client, "/skipped/inner");
        skippedGroup.StatusCode.Should().Be(HttpStatusCode.OK);

        _host.DefaultRequests.Should().ContainSingle();
    }

    [Fact]
    public async Task group_and_endpoint_requirements_verify_once_and_check_both()
    {
        await using var app = await _host.StartAsync(
            a =>
            {
                var group = a.MapGroup("/auth").RequireCaptcha();
                group.MapPost("/login", () => "login").RequireCaptcha(action: "login");
                group.MapPost("/checkout", () => "checkout").RequireCaptcha(action: "checkout");
            },
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var login = await _SendAsync(client, "/auth/login", token: _Token);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle();

        // The verifier answered for "login"; the endpoint's own action check still runs.
        using var checkout = await _SendAsync(client, "/auth/checkout", token: _Token);
        await _AssertProblemAsync(checkout, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().HaveCount(2);
    }

    [Fact]
    public async Task remote_ip_is_unwrapped_from_ipv4_mapped_ipv6()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            middleware: a =>
                a.Use(
                    (context, next) =>
                    {
                        context.Connection.RemoteIpAddress = IPAddress.Parse("::ffff:203.0.113.7");
                        return next(context);
                    }
                ),
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login", token: _Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle().Which.RemoteIp.Should().Be("203.0.113.7");
    }

    [Fact]
    public async Task verify_request_is_plain_and_ignores_client_idempotency_key()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var request = _Post(
            "/login",
            content: new FormUrlEncodedContent(
                new Dictionary<string, string>
                {
                    ["cf-turnstile-response"] = _Token,
                    ["idempotency_key"] = "client-chosen",
                }
            )
        );
        request.Headers.Add("idempotency_key", "client-chosen");

        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle().Which.GetType().Should().Be<CaptchaVerifyRequest>();
    }

    [Fact]
    public async Task form_token_is_read_and_form_is_still_bound_by_the_handler()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/form", ([FromForm] string name) => name).RequireCaptcha().DisableAntiforgery(),
            cancellationToken: AbortToken
        );

        using var request = _Post(
            "/form",
            content: new FormUrlEncodedContent(
                new Dictionary<string, string> { ["g-recaptcha-response"] = _Token, ["name"] = "bound" }
            )
        );
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("bound");
        _host.DefaultRequests.Should().ContainSingle().Which.Response.Should().Be(_Token);
    }

    [Fact]
    public async Task cross_site_form_is_refused_without_calling_the_verifier()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/form", ([FromForm] string name) => name).RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var request = _Post(
            "/form",
            content: new FormUrlEncodedContent(
                new Dictionary<string, string> { ["g-recaptcha-response"] = _Token, ["name"] = "bound" }
            )
        );
        request.Headers.Add("Origin", "https://other.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task configured_form_field_names_replace_the_defaults()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.FormFieldNames.Add("captcha"),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var custom = await _SendAsync(client, "/login", content: _Form("captcha", _Token));
        custom.StatusCode.Should().Be(HttpStatusCode.OK);

        using var defaultField = await _SendAsync(client, "/login", content: _Form("cf-turnstile-response", _Token));
        await _AssertProblemAsync(defaultField, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
    }

    [Fact]
    public async Task custom_header_name_is_read()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.HeaderName = "X-Turnstile",
            cancellationToken: AbortToken
        );

        using var request = _Post("/login");
        request.Headers.Add("X-Turnstile", _Token);
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task form_token_is_ignored_when_form_tokens_are_off()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.AllowFormToken = false,
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(
            app.GetTestClient(),
            "/login",
            content: _Form("cf-turnstile-response", _Token)
        );

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
    }

    [Fact]
    public async Task multipart_token_is_ignored_by_default_and_read_when_allowed()
    {
        await using var off = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var refused = await _SendAsync(off.GetTestClient(), "/login", content: _Multipart());
        await _AssertProblemAsync(refused, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        await using var on = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.AllowMultipartFormToken = true,
            cancellationToken: AbortToken
        );

        using var accepted = await _SendAsync(on.GetTestClient(), "/login", content: _Multipart());
        accepted.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle().Which.Response.Should().Be(_Token);
    }

    [Fact]
    public async Task malformed_multipart_body_is_refused_as_invalid()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.AllowMultipartFormToken = true,
            cancellationToken: AbortToken
        );

        var content = new StringContent("not multipart", Encoding.UTF8);
        content.Headers.ContentType = new("multipart/form-data");

        using var response = await _SendAsync(app.GetTestClient(), "/login", content: content);

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task form_over_the_byte_limit_is_refused_without_calling_the_verifier()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.MaxFormBodyBytes = 1024,
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();
        var body = $"cf-turnstile-response={_Token}&padding={new string('a', 2048)}";

        using var declared = await _SendAsync(
            client,
            "/login",
            content: new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
        );
        await _AssertProblemAsync(declared, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);

        // A chunked body declares no Content-Length; the buffered read caps it.
        var chunked = new StreamContent(new NonSeekableStream(Encoding.UTF8.GetBytes(body)));
        chunked.Headers.ContentType = new("application/x-www-form-urlencoded");

        using var streamed = await _SendAsync(client, "/login", content: chunked);
        await _AssertProblemAsync(streamed, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);

        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task server_request_size_limit_failure_propagates_instead_of_invalid_captcha()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            middleware: a =>
                a.Use(
                    (context, next) =>
                    {
                        context.Request.Body = new ThrowingStream(
                            new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge)
                        );
                        return next(context);
                    }
                ),
            cancellationToken: AbortToken
        );

        var act = () => _SendAsync(app.GetTestClient(), "/login", content: _Form("cf-turnstile-response", _Token));

        var error = (await act.Should().ThrowAsync<BadHttpRequestException>()).Which;
        error.StatusCode.Should().Be(StatusCodes.Status413PayloadTooLarge);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task malformed_form_and_duplicate_tokens_are_refused_as_invalid()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        // A key past the form reader's 2048-character key limit makes the form unreadable.
        using var malformed = await _SendAsync(
            client,
            "/login",
            content: new StringContent($"{new string('k', 3000)}=v", Encoding.UTF8, "application/x-www-form-urlencoded")
        );
        await _AssertProblemAsync(malformed, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);

        using var duplicateField = await _SendAsync(
            client,
            "/login",
            content: new StringContent(
                "cf-turnstile-response=a&cf-turnstile-response=b",
                Encoding.UTF8,
                "application/x-www-form-urlencoded"
            )
        );
        await _AssertProblemAsync(duplicateField, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);

        using var duplicateHeader = _Post("/login");
        duplicateHeader.Headers.TryAddWithoutValidation(_HeaderName, ["a", "b"]);
        using var duplicateHeaderResponse = await client.SendAsync(duplicateHeader, AbortToken);
        await _AssertProblemAsync(
            duplicateHeaderResponse,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.InvalidCaptcha
        );

        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task whitespace_only_header_and_form_tokens_are_treated_as_missing()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var blankHeader = await _SendAsync(client, "/login", token: "   ");
        await _AssertProblemAsync(blankHeader, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        using var blankForm = await _SendAsync(client, "/login", content: _Form("cf-turnstile-response", "   "));
        await _AssertProblemAsync(blankForm, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
        _host.DefaultRequests.Should().BeEmpty();

        using var blankHeaderWithValidForm = await _SendAsync(
            client,
            "/login",
            token: "   ",
            content: _Form("cf-turnstile-response", _Token)
        );
        blankHeaderWithValidForm.StatusCode.Should().Be(HttpStatusCode.OK);

        using var blankFirstFieldWithValidSecond = await _SendAsync(
            client,
            "/login",
            content: new FormUrlEncodedContent(
                new Dictionary<string, string> { ["cf-turnstile-response"] = "   ", ["g-recaptcha-response"] = _Token }
            )
        );
        blankFirstFieldWithValidSecond.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().HaveCount(2);
        _host.DefaultRequests.Should().AllSatisfy(r => r.Response.Should().Be(_Token));
    }

    [Fact]
    public async Task oversized_token_is_refused_without_calling_the_verifier()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            configure: o => o.MaxTokenLength = 8,
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login", token: "123456789");

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task failed_verification_is_refused_as_invalid()
    {
        _host
            .DefaultVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CaptchaVerifyResult { Success = false });

        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login", token: _Token);

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
    }

    [Fact]
    public async Task verifier_failure_is_refused_with_503()
    {
        _host
            .DefaultVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns<CaptchaVerifyResult>(_ => throw new HttpRequestException("provider down"));

        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login", token: _Token);

        await _AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, CaptchaErrors.Codes.CaptchaUnavailable);
    }

    [Fact]
    public async Task verifier_failure_after_the_client_aborted_propagates()
    {
        _host
            .DefaultVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns<CaptchaVerifyResult>(_ => throw new OperationCanceledException());

        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            middleware: a =>
                a.Use(
                    (context, next) =>
                    {
                        context.RequestAborted = new CancellationToken(canceled: true);
                        return next(context);
                    }
                ),
            cancellationToken: AbortToken
        );

        var act = () => _SendAsync(app.GetTestClient(), "/login", token: _Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task missing_captcha_registration_fails_the_request()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            registerCaptcha: false,
            cancellationToken: AbortToken
        );

        // No token is sent: the deployment defect surfaces before the token is read.
        var act = () => _SendAsync(app.GetTestClient(), "/login");

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task named_provider_and_default_provider_name_select_the_verifier()
    {
        await using var app = await _host.StartAsync(
            a =>
            {
                a.MapPost("/named", () => "ok").RequireCaptcha(providerName: CaptchaTestHost.NamedProvider);
                a.MapPost("/default", () => "ok").RequireCaptcha(action: "signup");
            },
            configure: o => o.DefaultProviderName = CaptchaTestHost.NamedProvider,
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var named = await _SendAsync(client, "/named", token: _Token);
        named.StatusCode.Should().Be(HttpStatusCode.OK);

        using var byDefaultName = await _SendAsync(client, "/default", token: _Token);
        byDefaultName.StatusCode.Should().Be(HttpStatusCode.OK);

        _host.NamedRequests.Should().HaveCount(2);
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task unknown_named_provider_fails_the_request()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(providerName: "missing"),
            cancellationToken: AbortToken
        );

        var act = () => _SendAsync(app.GetTestClient(), "/login", token: _Token);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    #endregion

    #region Localization and problem details

    [Fact]
    public async Task rejection_detail_is_localized_and_ar_eg_differs_from_ar()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        var english = await _DetailAsync(client, "en");
        var arabic = await _DetailAsync(client, "ar");
        var egyptian = await _DetailAsync(client, "ar-EG");

        english.Should().Be("This request requires a CAPTCHA token. Complete the CAPTCHA and try again.");
        arabic.Should().Be("يتطلب هذا الطلب رمز تحقق CAPTCHA. أكمل التحقق ثم حاول مرة أخرى.");
        egyptian.Should().Be("الطلب ده محتاج رمز تحقق CAPTCHA. كمّل التحقق وجرّب تاني.");
    }

    [Fact]
    public async Task action_mismatch_is_refused_as_invalid_in_arabic()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/checkout", () => "ok").RequireCaptcha(action: "checkout"),
            cancellationToken: AbortToken
        );

        using var request = _Post("/checkout", token: _Token);
        request.Headers.AcceptLanguage.ParseAdd("ar");
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        var problem = await _AssertProblemAsync(
            response,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.InvalidCaptcha
        );
        problem
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be("فشل التحقق (CAPTCHA) أو انتهت صلاحيته. أكمل التحقق مرة أخرى.");
    }

    [Fact]
    public async Task fallback_problem_details_carry_type_title_and_instance()
    {
        await using var app = await _host.StartAsync(
            a => a.MapPost("/login", () => "ok").RequireCaptcha(),
            cancellationToken: AbortToken
        );

        using var response = await _SendAsync(app.GetTestClient(), "/login");

        var problem = await _AssertProblemAsync(
            response,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.CaptchaRequired
        );
        problem.GetProperty("type").GetString().Should().Be(HeadlessProblemDetailsConstants.Types.BadRequest);
        problem.GetProperty("title").GetString().Should().Be(HeadlessProblemDetailsConstants.Titles.BadRequest);
        problem.GetProperty("instance").GetString().Should().Be("/login");
    }

    [Fact]
    public async Task registered_problem_details_creator_builds_the_rejection()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .BadRequest(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(call => _CreatorProblem(StatusCodes.Status400BadRequest, call.ArgAt<Error?>(1)));
        creator
            .ServiceUnavailable(Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(call => _CreatorProblem(StatusCodes.Status503ServiceUnavailable, call.ArgAt<Error?>(2)));

        _host
            .NamedVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns<CaptchaVerifyResult>(_ => throw new TimeoutException());

        await using var app = await _host.StartAsync(
            a =>
            {
                a.MapPost("/login", () => "ok").RequireCaptcha();
                a.MapPost("/down", () => "ok").RequireCaptcha(providerName: CaptchaTestHost.NamedProvider);
                a.MapControllers();
            },
            services: s => s.AddSingleton(creator),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var minimal = await _SendAsync(client, "/login");
        var minimalProblem = await _AssertProblemAsync(
            minimal,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.CaptchaRequired
        );
        minimalProblem.GetProperty("title").GetString().Should().Be("from-creator");

        using var unavailable = await _SendAsync(client, "/down", token: _Token);
        var unavailableProblem = await _AssertProblemAsync(
            unavailable,
            HttpStatusCode.ServiceUnavailable,
            CaptchaErrors.Codes.CaptchaUnavailable
        );
        unavailableProblem.GetProperty("title").GetString().Should().Be("from-creator");

        using var mvc = await _SendAsync(client, "/mvc-protected/plain");
        var mvcProblem = await _AssertProblemAsync(mvc, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
        mvcProblem.GetProperty("title").GetString().Should().Be("from-creator");
    }

    [Fact]
    public async Task registered_problem_details_creator_receives_null_detail_so_localized_error_promotes()
    {
        var creator = Substitute.For<IProblemDetailsCreator>();
        creator
            .BadRequest(Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(call =>
            {
                var detail = call.ArgAt<string?>(0);
                var error = call.ArgAt<Error?>(1);
                var problem = _CreatorProblem(StatusCodes.Status400BadRequest, error);
                problem.Detail = detail ?? $"localized:{error?.Code}";
                return problem;
            });
        creator
            .ServiceUnavailable(Arg.Any<int?>(), Arg.Any<string?>(), Arg.Any<Error?>())
            .Returns(call =>
            {
                var detail = call.ArgAt<string?>(1);
                var error = call.ArgAt<Error?>(2);
                var problem = _CreatorProblem(StatusCodes.Status503ServiceUnavailable, error);
                problem.Detail = detail ?? $"localized:{error?.Code}";
                return problem;
            });

        _host
            .NamedVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns<CaptchaVerifyResult>(_ => throw new TimeoutException());

        await using var app = await _host.StartAsync(
            a =>
            {
                a.MapPost("/login", () => "ok").RequireCaptcha();
                a.MapPost("/down", () => "ok").RequireCaptcha(providerName: CaptchaTestHost.NamedProvider);
            },
            services: s => s.AddSingleton(creator),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var badRequest = await _SendAsync(client, "/login");
        var badRequestProblem = await _AssertProblemAsync(
            badRequest,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.CaptchaRequired
        );
        badRequestProblem
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be($"localized:{CaptchaErrors.Codes.CaptchaRequired}");

        using var unavailable = await _SendAsync(client, "/down", token: _Token);
        var unavailableProblem = await _AssertProblemAsync(
            unavailable,
            HttpStatusCode.ServiceUnavailable,
            CaptchaErrors.Codes.CaptchaUnavailable
        );
        unavailableProblem
            .GetProperty("detail")
            .GetString()
            .Should()
            .Be($"localized:{CaptchaErrors.Codes.CaptchaUnavailable}");
    }

    #endregion

    #region MVC

    [Fact]
    public async Task mvc_action_refuses_missing_token_before_binding_malformed_json()
    {
        await using var app = await _host.StartAsync(a => a.MapControllers(), cancellationToken: AbortToken);

        using var response = await _SendAsync(
            app.GetTestClient(),
            "/mvc/json",
            content: new StringContent("{bad", Encoding.UTF8, "application/json")
        );

        await _AssertProblemAsync(response, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);
    }

    [Theory]
    [InlineData("cf-turnstile-response")]
    [InlineData("g-recaptcha-response")]
    public async Task mvc_action_reads_form_token_and_still_binds_the_model(string field)
    {
        await using var app = await _host.StartAsync(a => a.MapControllers(), cancellationToken: AbortToken);

        using var request = _Post(
            "/mvc/form",
            content: new FormUrlEncodedContent(new Dictionary<string, string> { [field] = _Token, ["name"] = "bound" })
        );
        using var response = await app.GetTestClient().SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("bound");
        _host.DefaultRequests.Should().ContainSingle().Which.Response.Should().Be(_Token);
    }

    [Fact]
    public async Task mvc_named_provider_and_action_are_checked()
    {
        await using var app = await _host.StartAsync(a => a.MapControllers(), cancellationToken: AbortToken);

        using var response = await _SendAsync(app.GetTestClient(), "/mvc/named", token: _Token);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.NamedRequests.Should().ContainSingle();
        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task mvc_controller_and_action_attributes_verify_once_and_check_both()
    {
        await using var app = await _host.StartAsync(a => a.MapControllers(), cancellationToken: AbortToken);

        var client = app.GetTestClient();

        using var plain = await _SendAsync(client, "/mvc-protected/plain", token: _Token);
        plain.StatusCode.Should().Be(HttpStatusCode.OK);

        using var login = await _SendAsync(client, "/mvc-protected/login", token: _Token);
        login.StatusCode.Should().Be(HttpStatusCode.OK);

        using var checkout = await _SendAsync(client, "/mvc-protected/checkout", token: _Token);
        await _AssertProblemAsync(checkout, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);

        // One verification per request, though /login and /checkout carry two attributes each.
        _host.DefaultRequests.Should().HaveCount(3);
    }

    [Fact]
    public async Task mvc_skip_on_action_or_controller_wins()
    {
        await using var app = await _host.StartAsync(a => a.MapControllers(), cancellationToken: AbortToken);

        var client = app.GetTestClient();

        using var action = await _SendAsync(client, "/mvc-protected/skip");
        action.StatusCode.Should().Be(HttpStatusCode.OK);

        using var controller = await _SendAsync(client, "/mvc-skipped");
        controller.StatusCode.Should().Be(HttpStatusCode.OK);

        using var open = await _SendAsync(client, "/mvc/open");
        open.StatusCode.Should().Be(HttpStatusCode.OK);

        _host.DefaultRequests.Should().BeEmpty();
    }

    [Fact]
    public async Task map_controllers_convention_covers_every_action_and_keeps_attribute_checks()
    {
        await using var app = await _host.StartAsync(
            a => a.MapControllers().RequireCaptcha(),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var open = await _SendAsync(client, "/mvc/open");
        await _AssertProblemAsync(open, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        using var login = await _SendAsync(client, "/mvc-protected/login", token: _Token);
        login.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle();

        // The convention verifies first; the action's own "checkout" check still refuses a "login" token.
        using var checkout = await _SendAsync(client, "/mvc-protected/checkout", token: _Token);
        await _AssertProblemAsync(checkout, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().HaveCount(2);

        using var skipped = await _SendAsync(client, "/mvc-protected/skip");
        skipped.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task global_type_filter_registration_enforces_captcha_and_honors_skip()
    {
        await using var app = await _host.StartAsync(
            a => a.MapControllers(),
            services: s => s.Configure<MvcOptions>(o => o.Filters.Add<RequireCaptchaAttribute>()),
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var missing = await _SendAsync(client, "/mvc/open");
        await _AssertProblemAsync(missing, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        using var valid = await _SendAsync(client, "/mvc/open", token: _Token);
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.DefaultRequests.Should().ContainSingle();

        using var checkout = await _SendAsync(client, "/mvc-protected/checkout", token: _Token);
        await _AssertProblemAsync(checkout, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.DefaultRequests.Should().HaveCount(2);

        using var skipped = await _SendAsync(client, "/mvc-protected/skip");
        skipped.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task global_service_filter_registration_enforces_its_provider_and_action()
    {
        await using var app = await _host.StartAsync(
            a => a.MapControllers(),
            services: s =>
            {
                s.AddSingleton(
                    new RequireCaptchaAttribute
                    {
                        ProviderName = CaptchaTestHost.NamedProvider,
                        ExpectedAction = "signup",
                    }
                );
                s.Configure<MvcOptions>(o => o.Filters.AddService<RequireCaptchaAttribute>());
            },
            cancellationToken: AbortToken
        );

        var client = app.GetTestClient();

        using var missing = await _SendAsync(client, "/mvc/open");
        await _AssertProblemAsync(missing, HttpStatusCode.BadRequest, CaptchaErrors.Codes.CaptchaRequired);

        using var valid = await _SendAsync(client, "/mvc/open", token: _Token);
        valid.StatusCode.Should().Be(HttpStatusCode.OK);
        _host.NamedRequests.Should().ContainSingle();
        _host.DefaultRequests.Should().BeEmpty();

        _host
            .NamedVerifier.VerifyAsync(Arg.Any<CaptchaVerifyRequest>(), Arg.Any<CancellationToken>())
            .Returns(new CaptchaVerifyResult { Success = true, Action = "other" });

        using var wrongAction = await _SendAsync(client, "/mvc/open", token: _Token);
        await _AssertProblemAsync(wrongAction, HttpStatusCode.BadRequest, CaptchaErrors.Codes.InvalidCaptcha);
        _host.NamedRequests.Should().HaveCount(2);
        _host.DefaultRequests.Should().BeEmpty();
    }

    #endregion

    #region Helpers

    private static HttpRequestMessage _Post(string path, string? token = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = content };

        if (token is not null)
        {
            request.Headers.Add(_HeaderName, token);
        }

        return request;
    }

    private async Task<HttpResponseMessage> _SendAsync(
        HttpClient client,
        string path,
        string? token = null,
        HttpContent? content = null
    )
    {
        using var request = _Post(path, token, content);

        return await client.SendAsync(request, AbortToken);
    }

    private static StringContent _Json(string json) => new(json, Encoding.UTF8, "application/json");

    private static FormUrlEncodedContent _Form(string field, string value) =>
        new(new Dictionary<string, string> { [field] = value });

    private static MultipartFormDataContent _Multipart()
    {
        return new MultipartFormDataContent { { new StringContent(_Token), "cf-turnstile-response" } };
    }

    private async Task<string?> _DetailAsync(HttpClient client, string culture)
    {
        using var request = _Post("/login");
        request.Headers.AcceptLanguage.ParseAdd(culture);
        using var response = await client.SendAsync(request, AbortToken);

        var problem = await _AssertProblemAsync(
            response,
            HttpStatusCode.BadRequest,
            CaptchaErrors.Codes.CaptchaRequired
        );

        return problem.GetProperty("detail").GetString();
    }

    private async Task<JsonElement> _AssertProblemAsync(
        HttpResponseMessage response,
        HttpStatusCode status,
        string errorCode
    )
    {
        response.StatusCode.Should().Be(status);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/problem+json");

        var json = await response.Content.ReadAsStringAsync(AbortToken);
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement.Clone();

        root.GetProperty("status").GetInt32().Should().Be((int)status);
        root.GetProperty("error").GetProperty("code").GetString().Should().Be(errorCode);

        return root;
    }

    private static ProblemDetails _CreatorProblem(int status, Error? error)
    {
        var problem = new ProblemDetails { Status = status, Title = "from-creator" };
        problem.Extensions["error"] = error is null ? null : ProblemDetailsError.From(error);

        return problem;
    }

    /// <summary>A body stream that cannot report its length, so the client sends it chunked.</summary>
    private sealed class NonSeekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A body stream that fails on read, standing in for Kestrel's request-body size limit.</summary>
    private sealed class ThrowingStream(Exception error) : Stream
    {
        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => throw error;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(error);

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    #endregion
}
