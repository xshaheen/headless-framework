// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Net.Http.Headers;
using Headless.Testing.Tests;
using Headless.Tus;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Endpoint;

public sealed class TusAuthorizationTests : TestBase
{
    private const string _Route = TusEndpointTestHost.Route;

    [Fact]
    public async Task should_run_authorizer_on_every_non_options_tus_operation()
    {
        // given
        var log = new AuthorizationLog();
        var setup = new TusEndpointTestHostSetup
        {
            RegisterCurrentTenant = true,
            ConfigureServices = services => services.AddSingleton(log),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint("videos", static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<RecordingAuthorizer>(),
            Map = static endpoints => endpoints.MapHeadlessTus(_Route, "videos"),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        host.Tenant = "acme";

        // when
        using var optionsRequest = new HttpRequestMessage(HttpMethod.Options, _Route);
        using var optionsResponse = await host.Client.SendAsync(optionsRequest, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 10, metadata: "filename dmlkZW8ubXA0");
        var fileId = TusEndpointTestHost.FileIdOf(location);
        using var head = await host.HeadAsync(location);
        using var patch = await host.PatchAsync(location, new byte[4], offset: 0);
        using var delete = await host.DeleteAsync(location);

        // then - OPTIONS never runs the authorizer; every other operation receives its exact shape
        optionsResponse.StatusCode.Should().Be(HttpStatusCode.NoContent);
        head.StatusCode.Should().Be(HttpStatusCode.OK);
        patch.StatusCode.Should().Be(HttpStatusCode.NoContent);
        delete.StatusCode.Should().Be(HttpStatusCode.NoContent);

        log.Entries.Should()
            .Equal(
                (TusUploadOperation.Create, null, "videos", "acme", "alice"),
                (TusUploadOperation.ReadStatus, fileId, "videos", "acme", "alice"),
                (TusUploadOperation.Write, fileId, "videos", "acme", "alice"),
                (TusUploadOperation.Delete, fileId, "videos", "acme", "alice")
            );

        // and each one sees what the client created the upload with, and nothing the server recorded on it
        log.Metadata.Should()
            .HaveCount(4)
            .And.AllSatisfy(static metadata =>
                metadata
                    .Should()
                    .Equal(new Dictionary<string, string>(StringComparer.Ordinal) { ["filename"] = "video.mp4" })
            );
    }

    [Fact]
    public async Task should_give_the_authorizer_no_metadata_when_a_creating_request_sends_a_malformed_header()
    {
        // given
        var log = new AuthorizationLog();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(log),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<RecordingAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when - the value is not base64
        using var created = await host.CreateAsync(uploadLength: 10, metadata: "filename !!!");

        // then - the authorizer ran on an empty set, and the request is refused once the header is validated
        log.Metadata.Should().ContainSingle().Which.Should().BeEmpty();
        created.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("POST")]
    [InlineData("HEAD")]
    [InlineData("PATCH")]
    [InlineData("DELETE")]
    public async Task should_return_empty_404_with_tus_headers_when_authorizer_returns_not_found(string method)
    {
        // given - an upload created while allowed, then denied on the target operation
        var policy = new ToggleAuthorizerState();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(policy),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<ToggleAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 10);

        // when
        policy.NextResult = TusUploadAuthorizationResult.NotFound;
        using var response = await _SendAsync(host, method, location);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
        response.Headers.GetValues("Tus-Resumable").Should().ContainSingle().Which.Should().Be("1.0.0");
        response.Headers.CacheControl!.NoStore.Should().BeTrue();
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_return_custom_status_and_plain_text_reason_when_authorizer_refuses_mid_upload()
    {
        // given
        var policy = new ToggleAuthorizerState();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(policy),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<ToggleAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 10);

        // when - target locks between create and HEAD / PATCH
        policy.NextResult = TusUploadAuthorizationResult.Failure(StatusCodes.Status403Forbidden, "Target is locked.");
        using var head = await host.HeadAsync(location);
        using var patch = await host.PatchAsync(location, new byte[4], offset: 0);

        // then
        head.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        head.Headers.GetValues("Tus-Resumable").Should().ContainSingle().Which.Should().Be("1.0.0");
        head.Headers.CacheControl!.NoStore.Should().BeTrue();

        patch.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        patch.Headers.GetValues("Tus-Resumable").Should().ContainSingle().Which.Should().Be("1.0.0");
        patch.Content.Headers.ContentType.Should().Be(new MediaTypeHeaderValue("text/plain"));
        (await patch.Content.ReadAsStringAsync(AbortToken)).Should().Be("Target is locked.");
    }

    [Fact]
    public async Task should_run_authorizers_in_declaration_order_and_stop_on_first_refusal()
    {
        // given
        List<string> calls = [];
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(calls),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<FirstRefusingAuthorizer>()
                    .AuthorizeWith<SecondAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var response = await host.CreateAsync(uploadLength: 10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync(AbortToken)).Should().Be("first refused");
        calls.Should().Equal("first");
    }

    [Fact]
    public async Task should_not_invoke_authorizer_when_built_in_owner_or_stamp_check_refuses()
    {
        // given
        var log = new AuthorizationLog();
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = services => services.AddSingleton(log),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<RecordingAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);
        var location = await host.CreateUploadAsync(uploadLength: 10);
        log.Entries.Clear();

        // when - anonymous create and another user's HEAD both fail before custom authorizers run
        host.User = null;
        using var anonymous = await host.CreateAsync(uploadLength: 10);
        host.User = "bob";
        using var otherUser = await host.HeadAsync(location);

        // then
        anonymous.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        otherUser.StatusCode.Should().Be(HttpStatusCode.NotFound);
        log.Entries.Should().BeEmpty();
    }

    [Fact]
    public async Task should_resolve_scoped_services_inside_an_unregistered_authorizer()
    {
        // given - ScopedAuthorizer is not manually added to DI; AuthorizeWith registers it as scoped
        var setup = new TusEndpointTestHostSetup
        {
            ConfigureServices = static services => services.AddScoped<ScopedRequestToken>(),
            ConfigureTus = static (tus, store) =>
                tus.UseStore(store)
                    .AddUploadEndpoint(static options => options.MaxSize = TusEndpointTestHost.DefaultMaxSize)
                    .AuthorizeWith<ScopedAuthorizer>(),
        };
        await using var host = await TusEndpointTestHost.StartAsync(setup, AbortToken);

        // when
        using var response = await host.CreateAsync(uploadLength: 10);

        // then
        response.StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Theory]
    [InlineData(200)]
    [InlineData(399)]
    [InlineData(600)]
    public void should_reject_non_error_status_codes_on_authorization_failure(int statusCode)
    {
        var act = () => TusUploadAuthorizationResult.Failure(statusCode, "bad");

        act.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void should_reject_blank_message_on_authorization_failure(string message)
    {
        var act = () => TusUploadAuthorizationResult.Failure(StatusCodes.Status403Forbidden, message);

        act.Should().Throw<ArgumentException>();
    }

    private static Task<HttpResponseMessage> _SendAsync(TusEndpointTestHost host, string method, string location)
    {
        return method switch
        {
            "POST" => host.CreateAsync(uploadLength: 10),
            "HEAD" => host.HeadAsync(location),
            "PATCH" => host.PatchAsync(location, new byte[4], offset: 0),
            "DELETE" => host.DeleteAsync(location),
            _ => throw new ArgumentOutOfRangeException(nameof(method), method, message: null),
        };
    }

    private sealed class AuthorizationLog
    {
        public List<(
            TusUploadOperation Operation,
            string? FileId,
            string EndpointName,
            string? TenantId,
            string OwnerKey
        )> Entries { get; } = [];

        public List<IReadOnlyDictionary<string, string>> Metadata { get; } = [];
    }

    private sealed class RecordingAuthorizer(AuthorizationLog log) : ITusUploadAuthorizer
    {
        public ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
            TusUploadAuthorizationRequest request,
            CancellationToken cancellationToken
        )
        {
            request.HttpContext.Should().NotBeNull();
            log.Entries.Add(
                (request.Operation, request.FileId, request.EndpointName, request.TenantId, request.OwnerKey)
            );

            log.Metadata.Add(request.Metadata);

            return ValueTask.FromResult(TusUploadAuthorizationResult.Allow);
        }
    }

    private sealed class ToggleAuthorizerState
    {
        public TusUploadAuthorizationResult NextResult { get; set; } = TusUploadAuthorizationResult.Allow;
    }

    private sealed class ToggleAuthorizer(ToggleAuthorizerState state) : ITusUploadAuthorizer
    {
        public ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
            TusUploadAuthorizationRequest request,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(state.NextResult);
        }
    }

    private sealed class FirstRefusingAuthorizer(List<string> calls) : ITusUploadAuthorizer
    {
        public ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
            TusUploadAuthorizationRequest request,
            CancellationToken cancellationToken
        )
        {
            calls.Add("first");

            return ValueTask.FromResult(
                TusUploadAuthorizationResult.Failure(StatusCodes.Status409Conflict, "first refused")
            );
        }
    }

    private sealed class SecondAuthorizer(List<string> calls) : ITusUploadAuthorizer
    {
        public ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
            TusUploadAuthorizationRequest request,
            CancellationToken cancellationToken
        )
        {
            calls.Add("second");

            return ValueTask.FromResult(TusUploadAuthorizationResult.Allow);
        }
    }

    private sealed class ScopedRequestToken
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class ScopedAuthorizer(ScopedRequestToken token) : ITusUploadAuthorizer
    {
        public ValueTask<TusUploadAuthorizationResult> AuthorizeAsync(
            TusUploadAuthorizationRequest request,
            CancellationToken cancellationToken
        )
        {
            return ValueTask.FromResult(
                token.Id != Guid.Empty
                    ? TusUploadAuthorizationResult.Allow
                    : TusUploadAuthorizationResult.Failure(StatusCodes.Status500InternalServerError)
            );
        }
    }
}
