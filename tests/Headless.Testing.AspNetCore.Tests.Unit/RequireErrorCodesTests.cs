// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Headless.Api;
using Headless.Domain;
using Headless.Hosting;
using Headless.Mediator;
using Headless.Primitives;
using Headless.Testing.AspNetCore;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tests.Shop;

namespace Tests;

public sealed class RequireErrorCodesTests : TestBase
{
    private const string _Closed = ShopErrors.Codes.Closed;

    private static readonly Assembly _Shop = typeof(ShopEndpoints).Assembly;

    // One context, so that a compiled assembly finds the ones it calls.
    private readonly AssemblyLoadContext _packages = new("Acme");

    [Theory]
    [InlineData("GET /lambda", "ShopEndpoints.Map → ShopErrors.Closed")]
    [InlineData("GET /helper", "ShopEndpoints.Map → Rules.Check → ShopErrors.Closed")]
    [InlineData("GET /thrown", "ShopEndpoints.Map → Rules.Throw → ShopErrors.Closed")]
    [InlineData("GET /nested-lambda", "ShopEndpoints.Map → Rules.Check → ShopErrors.Closed")]
    [InlineData("GET /method-group", "ShopEndpoints.Map → Rules.Check → ShopErrors.Closed")]
    [InlineData("GET /catalog-method-group", "ShopEndpoints.Map → ShopErrors.Closed")]
    [InlineData("GET /local-function", "ShopEndpoints.Map → ShopErrors.Closed")]
    [InlineData("GET /closure", "ShopEndpoints.Map → ShopErrors.Closed")]
    [InlineData("GET /async", "ShopEndpoints.Map → Rules.CheckAsync → ShopErrors.Closed")]
    [InlineData("GET /runtime-async", "ShopEndpoints.Map → Rules.CheckInRuntimeAsync → ShopErrors.Closed")]
    [InlineData("GET /iterator", "ShopEndpoints.Map → Rules.List → ShopErrors.Closed")]
    [InlineData("GET /async-iterator", "ShopEndpoints.Map → Rules.ListAsync → ShopErrors.Closed")]
    [InlineData("GET /getter", "ShopEndpoints.Map → Rules.Current → ShopErrors.Closed")]
    [InlineData("GET /static-field", "ShopEndpoints.Map → ShopEndpoints._Closed → ShopErrors.Closed")]
    [InlineData("GET /static-property", "ShopEndpoints.Map → Rules.Default → ShopErrors.Closed")]
    [InlineData("GET /match", "ShopEndpoints.Map → ShopErrors.Closed")]
    [InlineData("GET /map", "ShopEndpoints.Map → Rules.Check → ShopErrors.Closed")]
    [InlineData("GET /bind", "ShopEndpoints.Map → Rules.Reserve → ShopErrors.Closed")]
    [InlineData("GET /generic-method", "ShopEndpoints.Map → Rules.Ensure → ShopErrors.Closed")]
    [InlineData("GET /generic-class", "ShopEndpoints.Map → Repository<Order>.Get → ShopErrors.Closed")]
    [InlineData("GET /generic-interface", "ShopEndpoints.Map → ClosedRepository<Order>.Get → ShopErrors.Closed")]
    [InlineData("GET /interface", "ShopEndpoints.Map → ClosedPricing.Price → ShopErrors.Closed")]
    [InlineData("GET /keyed", "ShopEndpoints.Map → ClosedKeyed.Run → ShopErrors.Closed")]
    [InlineData("GET /unregistered", "ShopEndpoints.Map → Unregistered.Run → ShopErrors.Closed")]
    [InlineData("GET /decorator", "ShopEndpoints.Map → CountedStock.Take → ClosedStock.Take → ShopErrors.Closed")]
    [InlineData(
        "GET /decorator-lambda",
        "ShopEndpoints.Map → CountedShelf<Order>.Take → ClosedShelf<Order>.Take → ShopErrors.Closed"
    )]
    [InlineData("GET /all-registrations", "ShopEndpoints.Map → Pipeline.Run → ClosedStep.Run → ShopErrors.Closed")]
    [InlineData("GET /get-services", "ShopEndpoints.Map → ClosedCheck.Run → ShopErrors.Closed")]
    [InlineData("GET /interface-method-group", "ShopEndpoints.Map → ClosedPricing.Price → ShopErrors.Closed")]
    [InlineData("GET /unavailable", "ShopEndpoints.Map → Unavailable.Run → ShopErrors.Closed")]
    [InlineData("GET /filter", "ShopEndpoints.Map → Rules.Filter → Rules.Current → ShopErrors.Closed")]
    [InlineData("GET /finally", "ShopEndpoints.Map → Rules.Finish → Rules.Throw → ShopErrors.Closed")]
    [InlineData("GET /switch", "ShopEndpoints.Map → Rules.Switch → ShopErrors.Closed")]
    [InlineData("GET /array", "ShopEndpoints.Map → Rules.First → ClosedLedger.Read → ShopErrors.Closed")]
    [InlineData("GET /struct", "ShopEndpoints.Map → Till.Open → ShopErrors.Closed")]
    [InlineData("GET /generic-async", "ShopEndpoints.Map → Rules.EnsureAsync → ShopErrors.Closed")]
    [InlineData(
        "GET /generic-async-class",
        "ShopEndpoints.Map → Repository<Order>.GetAsync → Repository<Order>.Get → ShopErrors.Closed"
    )]
    [InlineData("GET /static-hook", "ShopEndpoints.Map → Hooks.OnRun → new Hooks → ShopErrors.Closed")]
    [InlineData("GET /unlisted-service", "ShopEndpoints.Map → HiddenKeyring.Read → ShopErrors.Closed")]
    [InlineData("GET /get-enumerable", "ShopEndpoints.Map → ClosedProbe.Run → ShopErrors.Closed")]
    [InlineData("GET /service-constructor", "ShopEndpoints.Map → new Vault → ShopErrors.Closed")]
    [InlineData("GET /service-initializer", "ShopEndpoints.Map → new LazyVault → ShopErrors.Closed")]
    [InlineData("GET /new-generic", "ShopEndpoints.Map → Rules.New → new Broken → ShopErrors.Closed")]
    [InlineData("GET /bound", "ShopEndpoints.Map → Coupon.BindAsync → ShopErrors.Closed")]
    [InlineData("GET /bound-constructor", "ShopEndpoints.Map → Coupon.BindAsync → ShopErrors.Closed")]
    [InlineData("GET /bound-property", "ShopEndpoints.Map → Coupon.BindAsync → ShopErrors.Closed")]
    [InlineData("GET /boxed", "ShopEndpoints.Map → Rules.CheckBoxed → ShopErrors.Closed")]
    [InlineData("GET /request-type", "ShopEndpoints.Map → Rules.CheckAudited → ShopErrors.Closed")]
    [InlineData("GET /static-constructor", "ShopEndpoints.Map → Fallback.Reason → ShopErrors.Closed")]
    [InlineData("GET /assigned-in-finally", "ShopEndpoints.Map → Rules.CheckAfterFinally → ShopErrors.Closed")]
    [InlineData("GET /template-method", "ShopEndpoints.Map → Report.Run → WeekendReport.Title → ShopErrors.Closed")]
    [InlineData("GET /static-abstract", "ShopEndpoints.Map → Rules.Create → Parcel.Create → ShopErrors.Closed")]
    [InlineData("GET /callback", "ShopEndpoints.Map → ClosedComparer.Compare → ShopErrors.Closed")]
    [InlineData("POST /request", "CloseShopHandler.HandleAsync → ShopService.Close → ShopErrors.Closed")]
    [InlineData(
        "POST /sent-request",
        "ShopEndpoints.Map → CloseShopHandler.HandleAsync → ShopService.Close → ShopErrors.Closed"
    )]
    [InlineData("POST /dispatched-request", "ShopEndpoints.Map → OpenShopHandler.HandleAsync → ShopErrors.Closed")]
    [InlineData("POST /helper-request", "ShopEndpoints.Map → OpenShopHandler.HandleAsync → ShopErrors.Closed")]
    [InlineData(
        "POST /second-request",
        "RestartShopHandler.HandleAsync → CloseShopHandler.HandleAsync → ShopService.Close → ShopErrors.Closed"
    )]
    [InlineData("POST /behavior", "AuditBehavior.InvokeAsync → ShopErrors.Closed")]
    [InlineData("POST /event", "ShopEndpoints.Map → Order.Place → OrderPlacedHandler.HandleAsync → ShopErrors.Closed")]
    [InlineData(
        "POST /open-event",
        "ShopEndpoints.Map → Order.Ship → ShipmentHandler<OrderShipped>.HandleAsync → ShopErrors.Closed"
    )]
    [InlineData("POST /unit-of-work", "ShopEndpoints.Map → ShopErrors.Closed")]
    public async Task should_follow_code_to_an_undeclared_error(string endpoint, string path)
    {
        await using var app = await _StartShopAsync();

        _LineOf(_Failure(app), endpoint)
            .Should()
            .Be($"  {endpoint}: {_Closed} through {path}. " + "Add .ProducesErrorCodes(ShopErrors.Codes.Closed).");
    }

    [Theory]
    [InlineData("GET /get-services", "ShopEndpoints.Map → ClosedCheck.Run → ShopErrors.Closed")]
    [InlineData("POST /request", "CloseShopHandler.HandleAsync → ShopService.Close → ShopErrors.Closed")]
    public async Task should_follow_a_class_that_a_generated_module_registers(string endpoint, string path)
    {
        // given - the calls that a module writes for a class that has a role and for a class that a handler takes
        await using var app = await _StartAsync(ShopEndpoints.Map, services =>
        {
            ShopEndpoints.AddServices(services);
            services.RemoveAll<ICheck>();
            services.RemoveAll<ShopService>();
            ModuleServices.AddRole<ICheck, ClosedCheck>(services, ServiceLifetime.Scoped);
            ModuleServices.AddMissing(services, ServiceDescriptor.Scoped<ShopService, ShopService>());
        });

        // then
        _LineOf(_Failure(app), endpoint).Should().StartWith($"  {endpoint}: {_Closed} through {path}.");
    }

    [Theory]
    [InlineData("GET /literal", ShopEndpoints.Suspended, "Error.Conflict", "Status409Conflict")]
    [InlineData("GET /constructor", ShopEndpoints.Suspended, "new ForbiddenError", "Status403Forbidden")]
    [InlineData("GET /initializer", ShopEndpoints.Suspended, "Error.Code", "Status404NotFound")]
    [InlineData("GET /custom-error", ShopEndpoints.Suspended, "new ConflictError", "Status409Conflict")]
    [InlineData("GET /parameter", ShopEndpoints.Suspended, "new ConflictError", "Status409Conflict")]
    [InlineData("GET /parameter-async", ShopEndpoints.Suspended, "new ConflictError", "Status409Conflict")]
    [InlineData("GET /choice", ShopEndpoints.Suspended, "new ConflictError", "Status409Conflict")]
    [InlineData("GET /choice", _Closed, "new ConflictError", ".ProducesErrorCodes(ShopErrors.Codes.Closed)")]
    [InlineData(
        "GET /group",
        ShopErrors.Codes.Payment.TooManyAttempts,
        "ShopErrors.Payment.TooManyAttempts",
        ".ProducesErrorCodes(ShopErrors.Codes.Payment.TooManyAttempts)"
    )]
    [InlineData(
        "GET /package-code",
        GeneralErrors.Codes.ConcurrencyFailure,
        "GeneralErrors.ConcurrencyFailure",
        "Status409Conflict"
    )]
    public async Task should_read_the_code_of_a_created_error(string endpoint, string code, string source, string fix)
    {
        await using var app = await _StartShopAsync();

        _LineOf(_Failure(app), $"{endpoint}: {code}").Should().Contain($"→ {source}. Add").And.Contain(fix);
    }

    [Fact]
    public async Task should_report_nothing_else()
    {
        await using var app = await _StartShopAsync();

        _Failure(app)
            .Should()
            .Contain("72 error code(s) an endpoint can answer but does not declare")
            .And.NotContain("/clean")
            .And.NotContain("cannot follow")
            .And.NotContain("no code it reaches creates")
            .And.NotContain("SuspendedPricing");
    }

    [Fact]
    public async Task should_name_the_status_of_a_code_created_as_another_kind_than_its_catalog_states()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/renamed", static () => Error.NotFound(_Closed, "It is gone.").ToHttpResult())
        );

        _Failure(app)
            .Should()
            .Contain("Add .ProducesErrorCode(StatusCodes.Status404NotFound, ShopErrors.Codes.Closed).");
    }

    [Fact]
    public async Task should_print_the_code_of_a_catalog_whose_constants_it_cannot_name()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/paused", static () =>
                Error.Conflict(HandWrittenCatalog.Paused, "It is paused.").ToHttpResult()
            )
        );

        _Failure(app).Should().Contain("Add .ProducesErrorCode(StatusCodes.Status409Conflict, \"shop:paused\").");
    }

    [Fact]
    public async Task should_not_take_a_code_for_a_constant_after_another_method_could_change_it()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/changed", static () => Rules.FailChangedAsync(ShopEndpoints.Suspended))
        );

        _Failure(app)
            .Should()
            .Contain("  Rules.FailChangedAsync: creates an error (new ConflictError) whose code is no constant")
            .And.NotContain("does not declare");
    }

    // Most applications still get a state machine from the compiler, and this repository's SDK turns it off.
    [Theory]
    [InlineData(typeof(Rules), nameof(Rules.CheckAsync))]
    [InlineData(typeof(Rules), nameof(Rules.EnsureAsync))]
    [InlineData(typeof(Rules), nameof(Rules.FailAsync))]
    [InlineData(typeof(Rules), nameof(Rules.FailChangedAsync))]
    [InlineData(typeof(Repository<Order>), nameof(Repository<>.GetAsync))]
    [InlineData(typeof(DeferredAuditBehavior), nameof(DeferredAuditBehavior.InvokeAsync))]
    public void should_have_a_sample_with_a_state_machine(Type type, string method)
    {
        type.GetMethod(method).Should().BeDecoratedWith<AsyncStateMachineAttribute>();
    }

    // With a state machine the test would prove nothing about code the runtime suspends.
    [Fact]
    public void should_have_a_sample_the_runtime_suspends()
    {
        typeof(Rules)
            .GetMethod(nameof(Rules.CheckInRuntimeAsync))
            .Should()
            .NotBeDecoratedWith<AsyncStateMachineAttribute>();
    }

    [Fact]
    public async Task should_compare_mvc_actions()
    {
        await using var app = await _StartAsync(
            static app => app.MapControllers(),
            static services =>
                services
                    .AddControllers()
                    .ConfigureApplicationPartManager(static manager =>
                    {
                        manager.ApplicationParts.Clear();
                        manager.FeatureProviders.Add(new ShopControllers());
                    })
        );

        _Failure(app)
            .Should()
            .Contain("1 error code(s) an endpoint can answer but does not declare")
            .And.Contain(
                $"GET /action: {_Closed} through ShopController.Get → ShopController._Check → ShopErrors.Closed. Add "
                    + "[ProducesErrorCode(ShopErrors.Codes.Closed)]."
            );
    }

    [Fact]
    public async Task should_report_a_declared_code_no_code_creates()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/open", static () => Rules.Default.Code)
                .ProducesErrorCodes(_Closed, ShopErrors.Codes.SoldOut)
                .ProducesErrorCode(StatusCodes.Status409Conflict, ShopEndpoints.Suspended)
                // The framework answers these, so the application's code cannot tell.
                .ProducesErrorCode(StatusCodes.Status409Conflict, CommonErrorCodes.Conflict)
                .ProducesErrorCode(StatusCodes.Status409Conflict, GeneralErrors.Codes.ConcurrencyFailure)
        );

        _Failure(app)
            .Should()
            .Contain("2 error code(s) an endpoint declares but no code it reaches creates")
            .And.Contain($"  GET /open: {ShopErrors.Codes.SoldOut}, looked for from RequireErrorCodesTests.")
            .And.Contain($"  GET /open: {ShopEndpoints.Suspended}, looked for")
            .And.NotContain("does not declare");
    }

    [Fact]
    public async Task should_accept_what_an_allowance_excuses()
    {
        await using var app = await _StartAsync(static app =>
        {
            app.MapGet("/hidden", static () => ShopErrors.Closed().ToHttpResult());
            app.MapGet("/open", static () => "ok").ProducesErrorCode(StatusCodes.Status409Conflict, _Closed);
        });

        _ShouldPass(app, static options =>
            options
                .AllowUndeclared("GET /hidden", _Closed, "The gateway replaces it.")
                .AllowUnreachable("GET /open", _Closed, "The gateway answers it.")
        );
    }

    [Fact]
    public async Task should_report_an_allowance_that_excuses_nothing()
    {
        await using var app = await _StartAsync(static app =>
            app.MapGet("/open", static () => ShopErrors.Closed().ToHttpResult())
                .ProducesErrorCode(StatusCodes.Status409Conflict, _Closed)
        );

        _Failure(app, static options =>
                options
                    .AllowUndeclared("GET /open", _Closed, "It was declared since.")
                    .AllowUnreachable("GET /gone", _Closed, "The endpoint is gone.")
                    .AllowUnseenCalls("Rules.Gone", "The method is gone.")
            )
            .Should()
            .Contain("3 error code allowance(s) that excuse nothing")
            .And.Contain($"AllowUndeclared(\"GET /open\", \"{_Closed}\")")
            .And.Contain($"AllowUnreachable(\"GET /gone\", \"{_Closed}\")")
            .And.Contain("AllowUnseenCalls(\"Rules.Gone\")");
    }

    [Fact]
    public async Task should_report_an_allowance_without_a_named_assembly()
    {
        await using var app = await _StartAsync(static app => app.MapGet("/open", static () => "ok"));

        var act = () =>
            EndpointAssertions.ShouldBeValid(app.Services, static options =>
                options.AllowUndeclared("GET /open", _Closed, "Nothing is compared.")
            );

        act.Should().Throw<Exception>().WithMessage("*1 error code allowance(s) that excuse nothing*");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(null)]
    public async Task should_refuse_an_allowance_without_a_reason(string? reason)
    {
        await using var app = await _StartAsync(static app => app.MapGet("/open", static () => "ok"));

        Action<EndpointAssertionOptions>[] allowances =
        [
            options => options.AllowUndeclared("GET /open", _Closed, reason!),
            options => options.AllowUnreachable("GET /open", _Closed, reason!),
            options => options.AllowUnseenCalls("Rules.Fail", reason!),
        ];

        foreach (var allowance in allowances)
        {
            var act = () => EndpointAssertions.ShouldBeValid(app.Services, allowance);

            act.Should().Throw<ArgumentException>().Which.ParamName.Should().Be("reason");
        }
    }

    [Fact]
    public async Task should_reject_null_assemblies()
    {
        await using var app = await _StartAsync(static app => app.MapGet("/open", static () => "ok"));

        var assemblies = () => EndpointAssertions.ShouldBeValid(app.Services, static x => x.RequireErrorCodes(null!));
        var element = () =>
            EndpointAssertions.ShouldBeValid(app.Services, static x => x.RequireErrorCodes(_Shop, null!));

        assemblies.Should().Throw<ArgumentNullException>();
        element.Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task should_not_compare_codes_unless_asked()
    {
        await using var app = await _StartShopAsync();

        var act = () => EndpointAssertions.ShouldBeValid(app.Services);

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(nameof(UnseenEndpoints.MapReflection), "calls a method through reflection or 'dynamic'")]
    [InlineData(nameof(UnseenEndpoints.MapPropertyInfo), "calls a method through reflection or 'dynamic'")]
    [InlineData(nameof(UnseenEndpoints.MapActivator), "calls a method through reflection or 'dynamic'")]
    [InlineData(nameof(UnseenEndpoints.MapDynamicDelegate), "calls a method through reflection or 'dynamic'")]
    [InlineData(nameof(UnseenEndpoints.MapDynamic), "calls a method through reflection or 'dynamic'")]
    [InlineData(
        nameof(UnseenEndpoints.MapMissingImplementation),
        "calls UnseenEndpoints.IMissing.Run, and neither the host nor a named assembly has an implementation"
    )]
    [InlineData(
        nameof(UnseenEndpoints.MapUnavailable),
        "calls UnseenEndpoints.IUnlisted.Run, and neither the host nor a named assembly has an implementation"
    )]
    [InlineData(
        nameof(UnseenEndpoints.MapUnknownCode),
        "creates an error (new ConflictError) whose code is no constant"
    )]
    [InlineData(nameof(UnseenEndpoints.MapUnknownRequest), "sends a request the check knows only as IRequest")]
    [InlineData(nameof(UnseenEndpoints.MapInlineRequest), "sends a request the check knows only as IRequest")]
    [InlineData(
        nameof(UnseenEndpoints.MapUnhandledRequest),
        "sends UnseenEndpoints.Unhandled, for which the host has no handler it can create"
    )]
    [InlineData(
        nameof(UnseenEndpoints.MapStoredDelegate),
        "calls a stored Func<Int32, Int32, Int32, Int32, String>, and no code an endpoint reaches creates"
    )]
    [InlineData(
        nameof(UnseenEndpoints.MapStaticDelegate),
        "calls a stored Func<Int32, Int32, Int32, String>, and no code an endpoint reaches creates"
    )]
    [InlineData(
        nameof(UnseenEndpoints.MapCapturedDelegate),
        "uses a Func<String> that the code around the endpoint got as 'handler'"
    )]
    [InlineData(nameof(UnseenEndpoints.MapDelegateParameter), "takes a Func<String> from the services")]
    public async Task should_say_which_call_it_cannot_follow(string map, string problem)
    {
        await using var app = await _StartAsync(
            app => typeof(UnseenEndpoints).GetMethod(map)!.Invoke(null, [app]),
            static services =>
            {
                ShopEndpoints.AddServices(services);
                services.AddSingleton<UnseenEndpoints.Hooks>();
                services.AddSingleton<Func<string>>(static () => "ok");
                services.AddScoped<UnseenEndpoints.IUnlisted>(static _ => throw new InvalidOperationException());
            }
        );
        var failure = _Failure(app, options =>
            options.AllowUndeclared("POST /unseen", _Closed, "It is not the point.")
        );
        var endpoint = map is nameof(UnseenEndpoints.MapInlineRequest) ? "POST /unseen" : "GET /unseen";

        failure
            .Should()
            .Contain("1 call(s) the error code check cannot follow")
            .And.Contain($"  {endpoint}: {problem}");

        _ShouldPass(app, options => options.AllowUnseenCalls(endpoint, "It answers no code."));
    }

    [Fact]
    public async Task should_name_the_method_whose_call_it_cannot_follow()
    {
        await using var app = await _StartAsync(static app =>
        {
            UnseenEndpoints.MapNested(app);
            UnseenEndpoints.MapTwo(app);
        });

        // The allowance of one endpoint must not excuse its neighbor in the same mapping method.
        _Failure(app, static options => options.AllowUnseenCalls("GET /one", "It answers no code."))
            .Should()
            .Contain("2 call(s) the error code check cannot follow")
            .And.Contain("  GET /two: calls a method through reflection or 'dynamic'.")
            .And.Contain(
                "  Rules.Nest: calls Rules.Nest with type arguments that nest without an end. Reached by GET /unseen"
            );

        _ShouldPass(app, static options =>
            options
                .AllowUnseenCalls("GET /one", "It answers no code.")
                .AllowUnseenCalls("GET /two", "It answers no code.")
                .AllowUnseenCalls("Rules.Nest", "It creates no error.")
        );
    }

    // A behavior or a handler the host cannot create outside a request must not hide the others.
    [Fact]
    public async Task should_follow_every_behavior_and_event_handler_when_one_cannot_be_created()
    {
        await using var app = await _StartAsync(ShopEndpoints.Map, static services =>
        {
            ShopEndpoints.AddServices(services);
            services.AddSingleton<IRequestBehavior>(static _ => throw new InvalidOperationException("No request."));
            services.AddScoped<IDomainEventHandler<OrderPlaced>>(static _ =>
                throw new InvalidOperationException("No request.")
            );
        });

        _Failure(app)
            .Should()
            .Contain("POST /behavior: shop:closed through AuditBehavior.InvokeAsync → ShopErrors.Closed")
            .And.Contain("→ OrderPlacedHandler.HandleAsync → ShopErrors.Closed");
    }

    [Fact]
    public async Task should_not_call_a_code_unreachable_behind_a_call_it_cannot_follow()
    {
        await using var app = await _StartAsync(static app =>
        {
            var group = app.MapGroup("").ProducesErrorCode(StatusCodes.Status409Conflict, _Closed);
            UnseenEndpoints.MapReflection(group);
        });

        _Failure(app).Should().Contain("cannot follow").And.NotContain("no code it reaches creates");

        _ShouldPass(app, static options =>
            options.AllowUnseenCalls("GET /unseen", "It answers shop:closed, which is declared.")
        );
    }

    [Fact]
    public async Task should_name_an_assembly_it_was_not_given()
    {
        var check = _CompileCheck("Acme.Direct", _WriteLate);

        await using var app = await _StartAsync(app => app.MapGet("/other", check));

        _ShouldNameAssembly(app, "Acme.Direct, called by Checks.Run", check.Method.Module.Assembly);
    }

    [Fact]
    public async Task should_name_an_assembly_behind_one_without_errors()
    {
        var inner = _CompileCheck("Acme.Inner", _WriteLate).Method;
        var outer = _CompileCheck("Acme.Outer", body =>
        {
            body.Emit(OpCodes.Call, inner);
            body.Emit(OpCodes.Ret);
        });

        await using var app = await _StartAsync(app => app.MapGet("/other", outer));

        _ShouldNameAssembly(
            app,
            "Acme.Outer, called by Checks.Run",
            outer.Method.Module.Assembly,
            inner.Module.Assembly
        );
    }

    [Fact]
    public async Task should_name_an_assembly_behind_its_own_interface()
    {
        var assembly = _Compile("Acme.Service", static module =>
        {
            const MethodAttributes implementation = MethodAttributes.Public | MethodAttributes.Virtual;

            var contract = module.DefineType(
                "IOrders",
                TypeAttributes.Public | TypeAttributes.Interface | TypeAttributes.Abstract
            );
            contract.DefineMethod("Run", implementation | MethodAttributes.Abstract, typeof(string), []);
            var service = contract.CreateType();

            var type = module.DefineType("Orders", TypeAttributes.Public, typeof(object), [service]);
            _WriteLate(type.DefineMethod("Run", implementation, typeof(string), []).GetILGenerator());
            type.CreateType();
        });
        var service = assembly.GetType("IOrders")!;
        var run = typeof(RequireErrorCodesTests).GetMethod(
            nameof(_CallService),
            BindingFlags.NonPublic | BindingFlags.Static
        )!;

        // The endpoint's own code knows the interface alone.
        var call = _CompileCheck("Acme.Web", body =>
        {
            body.Emit(OpCodes.Call, run.MakeGenericMethod(service));
            body.Emit(OpCodes.Callvirt, service.GetMethod("Run")!);
            body.Emit(OpCodes.Ret);
        });

        await using var app = await _StartAsync(
            app => app.MapGet("/other", call),
            services => services.AddSingleton(service, assembly.GetType("Orders")!)
        );

        _Failure(app, options => options.RequireErrorCodes(call.Method.Module.Assembly))
            .Should()
            .Contain("  Acme.Service, called by Checks.Run")
            .And.NotContain("does not declare");

        _Failure(app, options => options.RequireErrorCodes(call.Method.Module.Assembly, assembly))
            .Should()
            .Contain("GET /other: acme:late through Checks.Run → Orders.Run → Error.Conflict.");
    }

    [Fact]
    public async Task should_name_the_assembly_of_a_behavior()
    {
        var assembly = _Compile("Acme.Behaviors", static module =>
        {
            var type = module.DefineType(
                "LateBehavior",
                TypeAttributes.Public,
                typeof(object),
                [typeof(IRequestBehavior)]
            );
            var handle = type.DefineMethod(
                nameof(IRequestBehavior.InvokeAsync),
                MethodAttributes.Public | MethodAttributes.Virtual
            );
            var parameters = handle.DefineGenericParameters("TRequest", "TResponse");
            parameters[0].SetInterfaceConstraints(typeof(IBaseRequest));
            parameters[1].SetInterfaceConstraints(typeof(IResultFactory<>).MakeGenericType(parameters[1]));
            handle.SetParameters(
                parameters[0],
                typeof(RequestNext<,>).MakeGenericType([.. parameters]),
                typeof(CancellationToken)
            );
            handle.SetReturnType(typeof(ValueTask<>).MakeGenericType(parameters[1]));
            var body = handle.GetILGenerator();
            _WriteLateError(body);
            body.Emit(OpCodes.Pop);
            body.Emit(OpCodes.Ldnull);
            body.Emit(OpCodes.Throw);
            type.CreateType();
        });

        await using var app = await _StartAsync(
            static app => app.MapPost<PlainRequest>("/other"),
            services =>
            {
                services.AddRequestHandler<PlainRequest, Result, PlainRequestHandler>();
                services.AddSingleton(typeof(IRequestBehavior), assembly.GetType("LateBehavior")!);
            }
        );

        _Failure(app).Should().Contain("  Acme.Behaviors, called by ");
        _Failure(app, options => options.RequireErrorCodes(assembly))
            .Should()
            .Contain("POST /other: acme:late through LateBehavior.InvokeAsync → Error.Conflict.");
    }

    [Fact]
    public async Task should_say_that_it_cannot_read_a_function_pointer()
    {
        var check = _CompileCheck("Acme.Pointer", static body =>
        {
            body.Emit(OpCodes.Ldftn, typeof(Environment).GetProperty(nameof(Environment.MachineName))!.GetMethod!);
            body.EmitCalli(OpCodes.Calli, CallingConventions.Standard, typeof(string), [], null);
            body.Emit(OpCodes.Ret);
        });

        await using var app = await _StartAsync(app => app.MapGet("/other", check));

        _Failure(app, options => options.RequireErrorCodes(check.Method.Module.Assembly))
            .Should()
            .Contain("  Checks.Run: has a body the check cannot read: it calls a function pointer");
    }

    private static void _ShouldNameAssembly(WebApplication app, string line, params Assembly[] assemblies)
    {
        _Failure(app)
            .Should()
            .Contain("1 assembly(ies) that can create errors but were not passed to RequireErrorCodes")
            .And.Contain($"  {line}")
            .And.NotContain("does not declare");

        _Failure(app, options => options.RequireErrorCodes(assemblies))
            .Should()
            .Contain("GET /other: acme:late through Checks.Run → Error.Conflict.")
            .And.NotContain("were not passed");
    }

    private static string _Failure(WebApplication app, Action<EndpointAssertionOptions>? configure = null)
    {
        var act = () => _Assert(app, configure);

        return act.Should().Throw<Exception>().Which.Message;
    }

    private static void _ShouldPass(WebApplication app, Action<EndpointAssertionOptions> configure)
    {
        var act = () => _Assert(app, configure);

        act.Should().NotThrow();
    }

    private static void _Assert(WebApplication app, Action<EndpointAssertionOptions>? configure)
    {
        EndpointAssertions.ShouldBeValid(app.Services, options =>
        {
            options.RequireErrorCodes(_Shop);
            configure?.Invoke(options);
        });
    }

    private static string _LineOf(string failure, string start)
    {
        return failure
            .Split(Environment.NewLine)
            .Should()
            .ContainSingle(x =>
                x.StartsWith($"  {start}", StringComparison.Ordinal)
                && !char.IsLetter(x[start.Length + 2])
                && x[start.Length + 2] != '-'
            )
            .Which;
    }

    private static Task<WebApplication> _StartShopAsync() => _StartAsync(ShopEndpoints.Map, ShopEndpoints.AddServices);

    private static async Task<WebApplication> _StartAsync(
        Action<WebApplication> map,
        Action<IServiceCollection>? configure = null
    )
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        configure?.Invoke(builder.Services);

        var app = builder.Build();
        map(app);
        await app.StartAsync(AbortToken);

        return app;
    }

    private static T _CallService<T>() =>
        throw new NotSupportedException("The check reads the call and never runs it.");

    private static void _WriteLate(ILGenerator body)
    {
        _WriteLateError(body);
        body.Emit(OpCodes.Callvirt, typeof(Error).GetProperty(nameof(Error.Message))!.GetMethod!);
        body.Emit(OpCodes.Ret);
    }

    private static void _WriteLateError(ILGenerator body)
    {
        body.Emit(OpCodes.Ldstr, "acme:late");
        body.Emit(OpCodes.Ldstr, "It is late.");
        body.Emit(OpCodes.Call, typeof(Error).GetMethod(nameof(Error.Conflict), [typeof(string), typeof(string)])!);
    }

    private Func<string> _CompileCheck(string name, Action<ILGenerator> write)
    {
        var assembly = _Compile(name, module =>
        {
            var type = module.DefineType("Checks", TypeAttributes.Public);
            write(
                type.DefineMethod("Run", MethodAttributes.Public | MethodAttributes.Static, typeof(string), [])
                    .GetILGenerator()
            );
            type.CreateType();
        });

        return assembly.GetType("Checks")!.GetMethod("Run")!.CreateDelegate<Func<string>>();
    }

    // Every assembly of this repository counts as the framework, so a package of the application has to be compiled here.
    private Assembly _Compile(string name, Action<ModuleBuilder> define)
    {
        var assembly = new PersistedAssemblyBuilder(new(name), typeof(object).Assembly);
        define(assembly.DefineDynamicModule(name));

        using var image = new MemoryStream();
        assembly.Save(image);
        image.Position = 0;

        return _packages.LoadFromStream(image);
    }

    private sealed class ShopControllers : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(ShopController).GetTypeInfo());
    }
}
