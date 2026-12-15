// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Idempotency;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Time.Testing;

namespace Tests;

public sealed class IdempotencyKeyRequiredTests : IdempotencyMiddlewareTestBase
{
    [Fact]
    public async Task should_refuse_a_request_without_a_key_with_400_when_the_endpoint_requires_one()
    {
        // given
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = _WithEndpoint(CreateContext(), new HttpIdempotencyMetadata(static o => o.KeyRequired = true));
        var nextCalled = false;

        // when
        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        // then
        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyKeyRequired);
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_refuse_keyless_request_when_decorated_with_require_idempotency_key_attribute()
    {
        // given
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var context = _WithEndpoint(CreateContext(), new RequireIdempotencyKeyAttribute());
        var nextCalled = false;

        // when
        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        // then
        nextCalled.Should().BeFalse();
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        (await ReadResponseAsync(context)).Should().Contain(HttpIdempotencyErrors.Codes.IdempotencyKeyRequired);
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_let_disable_response_replay_beat_require_idempotency_key_attribute_and_respect_override_order()
    {
        // given
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var disabled = _WithEndpoint(
            CreateContext(),
            new RequireIdempotencyKeyAttribute(),
            new DisableResponseReplayAttribute()
        );
        var optedOutByOrder = _WithEndpoint(
            CreateContext(),
            new RequireIdempotencyKeyAttribute(),
            new HttpIdempotencyMetadata(static o => o.KeyRequired = false)
        );
        var calls = 0;

        // when
        await middleware.InvokeAsync(disabled, _ => _Run(() => calls++));
        await middleware.InvokeAsync(optedOutByOrder, _ => _Run(() => calls++));

        // then
        calls.Should().Be(2);
        operations.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task should_expose_active_admission_through_ambient_accessor_and_restore_after_handler()
    {
        // given
        var operations = CreateAdmittingOperations();
        var admissionAccessor = AsyncLocalIdempotencyAdmissionAccessor.Instance;
        var middleware = CreateMiddleware(operations: operations, admissionAccessor: admissionAccessor);
        var context = CreateContext(idempotencyKey: "accessor-key");
        IdempotentAdmission? observedInsideHandler = null;

        admissionAccessor.Admission.Should().BeNull();

        // when
        await middleware.InvokeAsync(
            context,
            ctx =>
            {
                observedInsideHandler = admissionAccessor.Admission;
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                return Task.CompletedTask;
            }
        );

        // then
        observedInsideHandler.Should().NotBeNull();
        observedInsideHandler.Should().BeSameAs(context.GetHttpIdempotencyContext()!.Admission);
        admissionAccessor.Admission.Should().BeNull("ambient scope is restored once the handler exits");
    }

    [Fact]
    public void should_attach_openapi_contract_automatically_for_mvc_actions_with_require_idempotency_key_attribute()
    {
        // given
        var convention = new RequireIdempotencyKeyContractConvention(Monitor(new HttpIdempotencyOptions()));
        var controllerType = System.Reflection.IntrospectionExtensions.GetTypeInfo(typeof(ProbeIdempotentController));
        var controller = new Microsoft.AspNetCore.Mvc.ApplicationModels.ControllerModel(controllerType, []);

        var postAction = _CreateActionModel(
            controller,
            nameof(ProbeIdempotentController.Create),
            [new RequireIdempotencyKeyAttribute()],
            HttpMethods.Post
        );
        var getAction = _CreateActionModel(
            controller,
            nameof(ProbeIdempotentController.Read),
            [new RequireIdempotencyKeyAttribute()],
            HttpMethods.Get
        );
        var disabledAction = _CreateActionModel(
            controller,
            nameof(ProbeIdempotentController.OptedOut),
            [new RequireIdempotencyKeyAttribute(), new DisableResponseReplayAttribute()],
            HttpMethods.Post
        );
        controller.Actions.Add(postAction);
        controller.Actions.Add(getAction);
        controller.Actions.Add(disabledAction);

        var app = new Microsoft.AspNetCore.Mvc.ApplicationModels.ApplicationModel();
        app.Controllers.Add(controller);

        // when
        convention.Apply(app);

        // then
        var contract = postAction
            .Selectors[0]
            .EndpointMetadata.OfType<Headless.Api.HttpContractMetadata>()
            .Should()
            .ContainSingle()
            .Subject;
        contract.RequestHeaders.Should().BeEmpty();
        contract.IdempotencyKey!.Required.Should().BeTrue();
        getAction.Selectors[0].EndpointMetadata.OfType<Headless.Api.HttpContractMetadata>().Should().BeEmpty();
        disabledAction.Selectors[0].EndpointMetadata.OfType<Headless.Api.HttpContractMetadata>().Should().BeEmpty();
    }

    private static Microsoft.AspNetCore.Mvc.ApplicationModels.ActionModel _CreateActionModel(
        Microsoft.AspNetCore.Mvc.ApplicationModels.ControllerModel controller,
        string methodName,
        IReadOnlyList<object> attributes,
        string httpMethod
    )
    {
        var method = typeof(ProbeIdempotentController).GetMethod(methodName)!;
        var action = new Microsoft.AspNetCore.Mvc.ApplicationModels.ActionModel(method, attributes)
        {
            Controller = controller,
        };
        var selector = new Microsoft.AspNetCore.Mvc.ApplicationModels.SelectorModel();
        selector.ActionConstraints.Add(
            new Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint([httpMethod])
        );
        action.Selectors.Add(selector);
        return action;
    }

    private sealed class ProbeIdempotentController
    {
        public void Create() { }

        public void Read() { }

        public void OptedOut() { }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task should_refuse_a_blank_key_when_the_endpoint_requires_one(string key)
    {
        // given
        var middleware = CreateMiddleware(options: Monitor(new HttpIdempotencyOptions { KeyRequired = true }));
        var context = CreateContext(idempotencyKey: key);

        // when
        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task should_pass_through_a_keyless_request_the_middleware_would_not_handle_even_when_keys_are_required()
    {
        // given
        var middleware = CreateMiddleware(
            options: Monitor(new HttpIdempotencyOptions { KeyRequired = true, ShouldApply = static _ => false })
        );
        var getContext = CreateContext(method: "GET");
        var declinedContext = CreateContext();
        var calls = 0;

        // when
        await middleware.InvokeAsync(getContext, _ => _Run(() => calls++));
        await middleware.InvokeAsync(declinedContext, _ => _Run(() => calls++));

        // then
        calls.Should().Be(2, "a GET is outside Methods and ShouldApply declined the POST");
    }

    [Fact]
    public async Task should_pass_through_a_keyless_request_by_default()
    {
        // given
        var middleware = CreateMiddleware();
        var context = CreateContext();
        var nextCalled = false;

        // when
        await middleware.InvokeAsync(context, _ => _Run(() => nextCalled = true));

        // then
        nextCalled.Should().BeTrue();
    }

    [Fact]
    public async Task should_apply_every_attached_metadata_in_order_so_require_key_and_with_idempotency_compose()
    {
        // given
        var operations = CreateAdmittingOperations();
        var middleware = CreateMiddleware(operations: operations);
        var keyless = _WithEndpoint(
            CreateContext(),
            new HttpIdempotencyMetadata(static o => o.Retention = TimeSpan.FromDays(7)),
            new HttpIdempotencyMetadata(static o => o.KeyRequired = true)
        );
        var keyed = _WithEndpoint(
            CreateContext(idempotencyKey: "k1"),
            new HttpIdempotencyMetadata(static o => o.KeyRequired = true),
            new HttpIdempotencyMetadata(static o => o.Retention = TimeSpan.FromDays(7))
        );

        // when
        await middleware.InvokeAsync(keyless, _ => Task.CompletedTask);
        await middleware.InvokeAsync(
            keyed,
            static ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status201Created;
                return Task.CompletedTask;
            }
        );

        // then
        keyless.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest, "the later metadata still applies");
        await operations
            .Received(1)
            .AdmitAsync(
                Arg.Any<string>(),
                Arg.Any<IdempotencyFingerprint>(),
                Arg.Any<string?>(),
                Arg.Any<TimeSpan?>(),
                TimeSpan.FromDays(7),
                Arg.Any<CancellationToken>()
            );
    }

    [Fact]
    public async Task should_tell_a_client_refused_as_in_flight_when_the_holder_lease_runs_out()
    {
        // given
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 10, 8, 12, 0, 0, TimeSpan.Zero));
        var operations = Substitute.For<IIdempotentOperations>();
        AdmitReturns(
            operations,
            key =>
                IdempotentAdmission.InFlight(
                    new IdempotencyKey(TestTenant, key),
                    IdempotencyFingerprint.Compute("any"),
                    5,
                    clock.GetUtcNow().AddSeconds(41.2)
                )
        );
        var middleware = CreateMiddleware(operations: operations, timeProvider: clock);
        var context = CreateContext(idempotencyKey: "k1");

        // when
        await middleware.InvokeAsync(context, _ => Task.CompletedTask);

        // then
        context.Response.StatusCode.Should().Be(StatusCodes.Status409Conflict);
        context.Response.Headers.RetryAfter.ToString().Should().Be("42", "the delay is rounded up to whole seconds");
    }

    [Fact]
    public void should_attach_key_required_metadata_through_the_endpoint_extension()
    {
        // given
        var builder = new RouteGroupBuilderProbe();

        // when
        builder.RequireIdempotencyKey();

        // then
        var probe = new HttpIdempotencyOptions();
        builder
            .Metadata.OfType<HttpIdempotencyMetadata>()
            .Should()
            .ContainSingle()
            .Which.Should()
            .BeOfType<HttpIdempotencyMetadata>()
            .Which.Configure(probe);
        probe.KeyRequired.Should().BeTrue();
    }

    private static DefaultHttpContext _WithEndpoint(DefaultHttpContext context, params object[] metadata)
    {
        var endpoint = new Endpoint(
            requestDelegate: _ => Task.CompletedTask,
            metadata: new EndpointMetadataCollection(metadata),
            displayName: "test"
        );
        context.Features.Set<IEndpointFeature>(new EndpointFeature { Endpoint = endpoint });

        return context;
    }

    private static Task _Run(Action action)
    {
        action();

        return Task.CompletedTask;
    }

    private sealed class EndpointFeature : IEndpointFeature
    {
        public Endpoint? Endpoint { get; set; }
    }

    private sealed class RouteGroupBuilderProbe : Microsoft.AspNetCore.Builder.IEndpointConventionBuilder
    {
        public List<object> Metadata { get; } = [];

        public void Add(Action<Microsoft.AspNetCore.Builder.EndpointBuilder> convention)
        {
            var endpointBuilder = new RouteEndpointBuilder(
                _ => Task.CompletedTask,
                Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse("/"),
                0
            );
            convention(endpointBuilder);
            Metadata.AddRange(endpointBuilder.Metadata);
        }
    }
}
