// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using Headless.Api;
using Headless.Domain;
using Headless.Mediator;
using Headless.Primitives;
using Headless.UnitOfWork;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

[assembly: ResourceCatalog(typeof(Tests.Shop.HandWrittenCatalog))]

namespace Tests.Shop;

/// <summary>
/// An application whose endpoints each reach an error in one other way. No endpoint declares its code, except where a
/// comment says so.
/// </summary>
internal static class ShopEndpoints
{
    public const string Suspended = "shop:suspended";

    private static readonly ConflictError _Closed = ShopErrors.Closed();

    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("/lambda", static () => ShopErrors.Closed().ToHttpResult());
        app.MapGet("/helper", static () => Rules.Check(1));
        app.MapGet("/thrown", static () => Rules.Throw());
        app.MapGet("/nested-lambda", static () => new[] { 1 }.Select(static x => Rules.Check(x)).Count());
        app.MapGet("/method-group", static () => new[] { 1 }.Select(Rules.Check).Count());
        app.MapGet("/catalog-method-group", static () => _Run(ShopErrors.Closed).Code);
        app.MapGet("/local-function", static () =>
        {
            return check();

            static string check() => throw ShopErrors.Closed();
        });
        app.MapGet("/closure", static (int size) =>
        {
            return check();

            string check() => size > 1 ? "ok" : throw ShopErrors.Closed();
        });
        app.MapGet("/async", static async () => (await Rules.CheckAsync()).IsSuccess);
        app.MapGet("/runtime-async", static () => Rules.CheckInRuntimeAsync());
        app.MapGet("/iterator", static () => Rules.List().Count());
        app.MapGet("/async-iterator", static () => Rules.ListAsync());
        app.MapGet("/getter", static () => Rules.Current.Code);
        app.MapGet("/static-field", static () => _Closed.Code);
        app.MapGet("/static-property", static () => Rules.Default.Code);
        app.MapGet("/match", static () => Rules.Find().Match(static x => x, static _ => throw ShopErrors.Closed()));
        app.MapGet("/map", static () => Rules.Find().Map(Rules.Check).IsSuccess);
        app.MapGet("/bind", static () => Rules.Find().Bind(static x => Rules.Reserve(x)).IsSuccess);
        app.MapGet("/generic-method", static () => Rules.Ensure<Order, int>(new Order(), 1));
        app.MapGet("/generic-class", static ([FromServices] Repository<Order> orders) => orders.Get());
        app.MapGet("/generic-interface", static ([FromServices] IRepository<Order> orders) => orders.Get());
        app.MapGet("/interface", static ([FromServices] IPricing pricing) => pricing.Price());
        app.MapGet("/keyed", static ([FromKeyedServices("a")] IKeyed keyed) => keyed.Run());
        app.MapGet("/unregistered", static () => ((IUnregistered)new Unregistered()).Run());
        app.MapGet("/decorator", static ([FromServices] IStock stock) => stock.Take());
        app.MapGet("/decorator-lambda", static ([FromServices] IShelf<Order> shelf) => shelf.Take("a"));
        app.MapGet("/all-registrations", static ([FromServices] Pipeline pipeline) => pipeline.Run());
        app.MapGet("/get-services", static (HttpContext context) =>
        {
            foreach (var check in context.RequestServices.GetServices<ICheck>())
            {
                check.Run();
            }
        });
        app.MapGet("/interface-method-group", static ([FromServices] IPricing pricing) => Rules.Call(pricing.Price));
        app.MapGet("/unavailable", static ([FromServices] IUnavailable unavailable) => unavailable.Run());
        app.MapGet("/filter", static () => Rules.Filter());
        app.MapGet("/finally", static () => Rules.Finish());
        app.MapGet("/switch", static (int size) => Rules.Switch(size));
        app.MapGet("/array", static () => Rules.First([new ClosedLedger()]));
        app.MapGet("/struct", static () => new Till().Open());
        app.MapGet("/generic-async", static () => Rules.EnsureAsync(new Order()));
        app.MapGet("/generic-async-class", static ([FromServices] Repository<Order> orders) => orders.GetAsync());
        app.MapGet("/static-hook", static () => Hooks.OnRun!());
        app.MapGet("/unlisted-service", static ([FromServices] KeyringFactory keyrings) => keyrings.Create().Read());
        app.MapGet("/get-enumerable", static (HttpContext context) =>
        {
            foreach (var probe in context.RequestServices.GetRequiredService<IEnumerable<IProbe>>())
            {
                probe.Run();
            }
        });
        app.MapGet("/service-constructor", static ([FromServices] Vault vault) => vault.Name);
        app.MapGet("/service-initializer", static ([FromServices] LazyVault vault) => vault.Name);
        app.MapGet("/new-generic", static () => Rules.New<Broken>().Name);
        app.MapGet("/bound", static (Coupon coupon) => coupon.Text);
        app.MapGet("/bound-constructor", static ([AsParameters] CouponQuery query) => query.Coupon.Text);
        app.MapGet("/bound-property", static ([AsParameters] CouponFilter filter) => filter.Coupon?.Text);
        app.MapGet("/boxed", static () => Rules.CheckBoxed());
        app.MapGet("/request-type", static () => Rules.CheckAudited(new PlainRequest()));
        app.MapGet("/static-constructor", static () => Fallback.Reason.Code);
        app.MapGet("/assigned-in-finally", static () => Rules.CheckAfterFinally());
        app.MapGet("/template-method", static () => new WeekendReport().Run());
        app.MapGet("/static-abstract", static () => Rules.Create<Parcel>());
        app.MapGet("/callback", static () =>
            new List<int> { 2, 1 }
                .Order(new ClosedComparer())
                .First()
        );
        app.MapGet("/literal", static () => Error.Conflict(Suspended, "The shop is suspended.").ToHttpResult());
        app.MapGet("/constructor", static () => new ForbiddenError(Suspended, "The shop is suspended.").ToHttpResult());
        app.MapGet("/initializer", static () =>
            (Error.NotFound(CommonErrorCodes.NotFound, "") with { Code = Suspended }).Code
        );
        app.MapGet("/custom-error", static () => new SuspendedError().ToHttpResult());
        app.MapGet("/parameter", static () => Rules.Fail(Suspended));
        app.MapGet("/parameter-async", static () => Rules.FailAsync(Suspended));
        app.MapGet("/choice", static (bool open) => Rules.Fail(open ? Suspended : ShopErrors.Codes.Closed));
        app.MapGet("/group", static () =>
            ShopErrors.Payment.TooManyAttempts("a second", TimeSpan.FromSeconds(1)).ToHttpResult()
        );
        app.MapGet("/package-code", static () => GeneralErrors.ConcurrencyFailure().ToHttpResult());
        app.MapPost<CloseShop>("/request");
        app.MapPost("/sent-request", static async (CloseShop request, ISender sender, CancellationToken token) =>
            (await sender.Send(request, token)).ToHttpResult()
        );
        app.MapPost("/dispatched-request", static async (OpenShop request, ISender sender, CancellationToken token) =>
            (await sender.Send(request, token)).ToHttpResult()
        );
        app.MapPost("/helper-request", static (ISender sender) => Rules.SendAsync(sender, new OpenShop()));
        app.MapPost<RestartShop>("/second-request");
        app.MapPost<AuditedRequest>("/behavior");
        app.MapPost("/event", static () => new Order().Place());
        app.MapPost("/open-event", static () => new Order().Ship());
        app.MapPost("/unit-of-work", static (IUnitOfWorkFactory units, CancellationToken cancellationToken) =>
            units.RunAsync(static (_, _) => throw ShopErrors.Closed(), cancellationToken)
        );

        // Nothing here may be reported.
        app.MapGet("/clean-array", static () => Rules.Count());
        app.MapGet("/clean", static () => "ok");
        app.MapPost<PlainRequest>("/clean-request");
        app.MapGet("/clean-validation", static () => Error.Validation("name", ShopErrors.NameTaken()).ToHttpResult());
        app.MapGet("/clean-common", static () => Error.Conflict("Busy.").ToHttpResult());
        app.MapGet("/clean-carried", static (HttpContext context) =>
            context.Features.Get<Error>() is { } error ? Error.Forbidden(error.Code, "No.").ToHttpResult() : null
        );
        app.MapGet("/clean-declared", static () => ShopErrors.Closed().ToHttpResult())
            .ProducesErrorCode(StatusCodes.Status409Conflict, ShopErrors.Codes.Closed);
        app.MapGet("/clean-described", static () => ShopErrors.Closed().ToHttpResult())
            .WithMetadata(
                new HttpContractMetadata
                {
                    Responses =
                    [
                        new(StatusCodes.Status409Conflict, "The shop is closed.")
                        {
                            ErrorCodes = [ShopErrors.Codes.Closed],
                        },
                    ],
                }
            );
    }

    public static void AddServices(IServiceCollection services)
    {
        services.AddScoped<Repository<Order>>();
        services.AddScoped(typeof(IRepository<>), typeof(ClosedRepository<>));
        services.AddScoped<IUnavailable>(static _ => throw new InvalidOperationException("It needs a request."));
        services.AddScoped<ILedger, Ledger>();
        services.AddScoped<IKeyring, Keyring>();
        services.AddScoped<KeyringFactory>();
        services.AddScoped<HiddenKeyring>();
        services.AddScoped<IProbe, ClosedProbe>();
        services.AddScoped<IProbe, LastProbe>();
        services.AddScoped<Vault>();
        services.AddScoped<LazyVault>();
        services.AddScoped<IPricing, SuspendedPricing>();
        services.AddScoped<IPricing, ClosedPricing>();
        services.AddKeyedScoped<IKeyed, ClosedKeyed>("a");
        services.AddScoped<IStock>(static _ => new CountedStock(new ClosedStock()));
        services.AddScoped<IShelf<Order>>(static _ => new CountedShelf<Order>(new ClosedShelf<Order>()));
        services.AddScoped<Pipeline>();
        services.AddScoped<IStep, ClosedStep>();
        services.AddScoped<IStep, LastStep>();
        services.AddScoped<ICheck, ClosedCheck>();
        services.AddScoped<ICheck, LastCheck>();
        services.AddScoped<ShopService>();
        services.AddDomainEventHandler<OrderPlaced, OrderPlacedHandler>();
        services.AddDomainEventHandler(typeof(ShipmentHandler<>));
        services.AddUnitOfWork();
        services.AddSingleton<IRequestBehavior, AuditBehavior>();
        services.AddSingleton<IRequestBehavior, DeferredAuditBehavior>();
        services.AddRequestHandler<CloseShop, Result, CloseShopHandler>();
        services.AddRequestHandler<OpenShop, Result, OpenShopHandler>();
        services.AddRequestHandler<RestartShop, Result, RestartShopHandler>();
        services.AddRequestHandler<AuditedRequest, Result, AuditedRequestHandler>();
        services.AddRequestHandler<PlainRequest, Result, PlainRequestHandler>();
    }

    private static Error _Run(Func<CultureInfo?, Error> create) => create(null);
}

internal static class Rules
{
    public static ConflictError Default { get; } = ShopErrors.Closed();

    public static ConflictError Current => ShopErrors.Closed();

    public static string Check(int size) => size > 1 ? "ok" : throw ShopErrors.Closed();

    public static string Throw()
    {
        try
        {
            return Environment.MachineName;
        }
        catch (InvalidOperationException)
        {
            throw ShopErrors.Closed();
        }
    }

    [RuntimeAsyncMethodGeneration(false)]
    public static async Task<Result<int>> CheckAsync()
    {
        await Task.Yield();

        return ShopErrors.Closed();
    }

    [RuntimeAsyncMethodGeneration(true)]
    public static async Task<string> CheckInRuntimeAsync()
    {
        await Task.Yield();

        throw ShopErrors.Closed();
    }

    public static IEnumerable<string> List()
    {
        yield return "first";

        throw ShopErrors.Closed();
    }

    public static async IAsyncEnumerable<string> ListAsync()
    {
        yield return "first";

        await Task.Yield();

        throw ShopErrors.Closed();
    }

    public static Result<int> Find() => 1;

    public static Result<int> Reserve(int size) => size > 1 ? size : ShopErrors.Closed();

    public static Result<TOut> Bind<T, TOut>(this Result<T> result, Func<T, Result<TOut>> next)
        where T : notnull
        where TOut : notnull
    {
        return result.TryGetValue(out var value, out var error) ? next(value) : error;
    }

    public static string Ensure<T, TSize>(T item, TSize size)
        where T : IOpenable
    {
        return item.IsOpen ? $"{size}" : throw ShopErrors.Closed();
    }

    [RuntimeAsyncMethodGeneration(false)]
    public static async Task<string> EnsureAsync<T>(T item)
        where T : IOpenable
    {
        await Task.Yield();

        return item.IsOpen ? "open" : throw ShopErrors.Closed();
    }

    public static string Call(Func<string> call) => call();

    public static string Filter()
    {
        try
        {
            return Environment.MachineName;
        }
        catch (InvalidOperationException exception) when (exception.Message.Length > Current.Code.Length)
        {
            return "caught";
        }
    }

    public static string Finish()
    {
        var name = string.Empty;

        try
        {
            name = Environment.MachineName;
        }
        finally
        {
            if (name.Length == 0)
            {
                Throw();
            }
        }

        return name;
    }

    public static string Switch(int size)
    {
        return size switch
        {
            0 => "none",
            1 => "one",
            2 => "two",
            3 => throw ShopErrors.Closed(),
            _ => "many",
        };
    }

    public static string CheckAfterFinally()
    {
        var failed = false;

        try
        {
            Count();
        }
        finally
        {
            if (Environment.HasShutdownStarted)
            {
                failed = true;
            }
        }

        return failed ? throw ShopErrors.Closed() : "ok";
    }

    // The value is false, and the box around it is still an object.
    public static string CheckBoxed()
    {
        object? state = false;

        return state is null ? "ok" : throw ShopErrors.Closed();
    }

    // Another assembly can derive a request that is audited.
    public static string CheckAudited(PlainRequest request) => request is IAudited ? throw ShopErrors.Closed() : "ok";

    // An array of an application type belongs to its assembly, and reflection refuses to map its interfaces.
    public static int Count()
    {
        IReadOnlyList<Parcel> parcels = _Load();
        var count = 0;

        foreach (var parcel in parcels)
        {
            count += parcel.GetHashCode();
        }

        return count + parcels.Count;
    }

    public static T New<T>()
        where T : new()
    {
        return new T();
    }

    public static string Nest<T>(T value, int depth) =>
        depth == 0 ? $"{value}" : Nest(new List<T> { value }, depth - 1);

    private static Parcel[] _Load() => [new()];

    public static string First(ILedger[] ledgers) => ledgers[0].Read();

    public static string Create<T>()
        where T : IFactory
    {
        return T.Create();
    }

    public static ApiErrorHttpResult Fail(string code) => _Fail(code);

    [RuntimeAsyncMethodGeneration(false)]
    public static async Task<ApiErrorHttpResult> FailAsync(string code)
    {
        await Task.Yield();

        return _Fail(code);
    }

    [RuntimeAsyncMethodGeneration(false)]
    public static async Task<ApiErrorHttpResult> FailChangedAsync(string code)
    {
        await Task.Yield();
        _Change(ref code);

        return _Fail(code);
    }

    public static async Task<bool> SendAsync(ISender sender, IRequest<Result> request)
    {
        var result = await sender.Send(request);

        return result.IsSuccess;
    }

    private static ApiErrorHttpResult _Fail(string code) =>
        new ConflictError(code, "The shop is suspended.").ToHttpResult();

    private static void _Change(ref string code) => code = Environment.MachineName;
}

internal static class Fallback
{
    public static readonly ConflictError Reason;

#pragma warning disable CA1810, IDE0045 // The check has to read a static constructor that assigns the field in two places.
    static Fallback()
    {
        if (Environment.HasShutdownStarted)
        {
            Reason = Error.Conflict("Busy.");
        }
        else
        {
            Reason = ShopErrors.Closed();
        }
    }
#pragma warning restore CA1810, IDE0045
}

// Its class of constants has no name the check can take apart.
internal sealed class HandWrittenCatalog : IResourceCatalog
{
    public const string Paused = "shop:paused";

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        new(
            Paused,
            ResourceCatalogKind.Error,
            "Tests",
            "Tests.Shop.HandWrittenCatalog",
            nameof(Paused),
            nameof(HandWrittenCatalog)
        ),
    ];
}

internal interface IOpenable
{
    bool IsOpen { get; }
}

internal interface IFactory
{
    static abstract string Create();
}

internal sealed class Parcel : IFactory
{
    public static string Create() => throw ShopErrors.Closed();
}

internal sealed record SuspendedError() : ConflictError(ShopEndpoints.Suspended, "The shop is suspended.");

internal sealed record OrderPlaced;

internal sealed class OrderPlacedHandler : IDomainEventHandler<OrderPlaced>
{
    public ValueTask HandleAsync(EventContext<OrderPlaced> context, CancellationToken cancellationToken = default) =>
        throw ShopErrors.Closed();
}

internal interface IShipment;

internal sealed record OrderShipped : IShipment;

// The constraint keeps it away from the other events, as the container does.
internal sealed class ShipmentHandler<T> : IDomainEventHandler<T>
    where T : class, IShipment
{
    public ValueTask HandleAsync(EventContext<T> context, CancellationToken cancellationToken = default) =>
        throw ShopErrors.Closed();
}

internal sealed class Order : AggregateRoot, IOpenable
{
    public bool IsOpen => true;

    public void Place() => AddDomainEvent(new OrderPlaced());

    public void Ship() => AddDomainEvent(new OrderShipped());

    public override IReadOnlyList<object> GetKeys() => [];
}

internal static class Hooks
{
    public static Func<string>? OnRun { get; } = static () => throw ShopErrors.Closed();
}

internal readonly struct Till
{
    public string Open() => throw ShopErrors.Closed();
}

internal interface ILedger
{
    string Read();
}

internal sealed class Ledger : ILedger
{
    public string Read() => "ledger";
}

// The host registers the other one, so only code that creates this one gets it.
internal sealed class ClosedLedger : ILedger
{
    public string Read() => throw ShopErrors.Closed();
}

internal interface IKeyring
{
    string Read();
}

internal sealed class Keyring : IKeyring
{
    public string Read() => "keyring";
}

internal sealed class HiddenKeyring : IKeyring
{
    public string Read() => throw ShopErrors.Closed();
}

// The host registers another keyring, and this one is known only as the class it is registered as.
internal sealed class KeyringFactory(HiddenKeyring hidden)
{
    public IKeyring Create() => hidden;
}

internal interface IProbe
{
    void Run();
}

internal sealed class ClosedProbe : IProbe
{
    public void Run() => throw ShopErrors.Closed();
}

internal sealed class LastProbe : IProbe
{
    public void Run() { }
}

internal sealed class Vault
{
    public Vault()
    {
        if (Environment.HasShutdownStarted)
        {
            throw ShopErrors.Closed();
        }
    }

    public string Name => "vault";
}

internal sealed class LazyVault
{
    private readonly Lazy<string> _name = new(static () => throw ShopErrors.Closed());

    public string Name => _name.Value;
}

internal sealed class Broken
{
    public Broken() => throw ShopErrors.Closed();

    public string Name { get; } = "broken";
}

internal sealed record Coupon(string Text)
{
    public static ValueTask<Coupon?> BindAsync(HttpContext context) =>
        context.Request.Query.Count > 1 ? ValueTask.FromResult<Coupon?>(new("ok")) : throw ShopErrors.Closed();
}

internal sealed record CouponQuery(Coupon Coupon);

internal sealed class CouponFilter
{
    public Coupon? Coupon { get; set; }
}

internal interface IUnavailable
{
    string Run();
}

internal sealed class Unavailable : IUnavailable
{
    public string Run() => throw ShopErrors.Closed();
}

internal sealed class Repository<T>
{
    public string Get() => throw ShopErrors.Closed();

    [RuntimeAsyncMethodGeneration(false)]
    public async Task<string> GetAsync()
    {
        await Task.Yield();

        return Get();
    }
}

internal interface IRepository<T>
{
    string Get();
}

internal sealed class ClosedRepository<T> : IRepository<T>
{
    public string Get() => throw ShopErrors.Closed();
}

internal interface IPricing
{
    string Price();
}

// Registered before the one that wins, so no caller gets it.
internal sealed class SuspendedPricing : IPricing
{
    public string Price() => throw Error.Conflict(ShopEndpoints.Suspended, "The shop is suspended.");
}

internal sealed class ClosedPricing : IPricing
{
    string IPricing.Price() => throw ShopErrors.Closed();
}

internal interface IKeyed
{
    string Run();
}

internal sealed class ClosedKeyed : IKeyed
{
    public string Run() => throw ShopErrors.Closed();
}

internal interface IUnregistered
{
    string Run();
}

internal sealed class Unregistered : IUnregistered
{
    public string Run() => throw ShopErrors.Closed();
}

internal interface IStock
{
    string Take();
}

internal sealed class CountedStock(IStock inner) : IStock
{
    public string Take() => inner.Take();
}

internal sealed class ClosedStock : IStock
{
    public string Take() => throw ShopErrors.Closed();
}

internal interface IShelf<T>
{
    string Take(string name);
}

// Its lambda needs the instance and the parameter, so the compiler moves it to a class of its own.
internal sealed class CountedShelf<T>(IShelf<T> inner) : IShelf<T>
{
    public string Take(string name) => Rules.Call(() => inner.Take(name));
}

internal sealed class ClosedShelf<T> : IShelf<T>
{
    public string Take(string name) => throw ShopErrors.Closed();
}

internal interface IStep
{
    void Run();
}

internal sealed class ClosedStep : IStep
{
    public void Run() => throw ShopErrors.Closed();
}

internal sealed class LastStep : IStep
{
    public void Run() { }
}

internal sealed class Pipeline(IEnumerable<IStep> steps)
{
    public void Run()
    {
        foreach (var step in steps)
        {
            step.Run();
        }
    }
}

internal interface ICheck
{
    void Run();
}

internal sealed class ClosedCheck : ICheck
{
    public void Run() => throw ShopErrors.Closed();
}

internal sealed class LastCheck : ICheck
{
    public void Run() { }
}

internal abstract class Report
{
    public string Run() => Title();

    protected virtual string Title() => "report";
}

internal sealed class WeekendReport : Report
{
    protected override string Title() => throw ShopErrors.Closed();
}

internal sealed class ClosedComparer : IComparer<int>
{
    public int Compare(int x, int y) => throw ShopErrors.Closed();
}

internal sealed class ShopService
{
    public void Close() => throw ShopErrors.Closed();
}

internal sealed record CloseShop : IRequest;

internal sealed class CloseShopHandler(ShopService shop) : IRequestHandler<CloseShop>
{
    public ValueTask<Result> HandleAsync(CloseShop request, CancellationToken cancellationToken)
    {
        shop.Close();

        return ValueTask.FromResult(Result.Success);
    }
}

internal sealed record OpenShop : IRequest;

internal sealed class OpenShopHandler : IRequestHandler<OpenShop>
{
    public async ValueTask<Result> HandleAsync(OpenShop request, CancellationToken cancellationToken)
    {
        await Task.Yield();

        return ShopErrors.Closed();
    }
}

internal sealed record RestartShop : IRequest;

internal sealed class RestartShopHandler(ISender sender) : IRequestHandler<RestartShop>
{
    public async ValueTask<Result> HandleAsync(RestartShop request, CancellationToken cancellationToken)
    {
        var close = new CloseShop();

        return await sender.Send(close, cancellationToken);
    }
}

internal interface IAudited;

internal sealed record AuditedRequest : IRequest, IAudited;

internal sealed class AuditedRequestHandler : IRequestHandler<AuditedRequest>
{
    public ValueTask<Result> HandleAsync(AuditedRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

// Not sealed, as requests mostly are.
#pragma warning disable CA1852 // An unsealed request is the case the test needs.
internal record PlainRequest : IRequest;
#pragma warning restore CA1852

internal sealed class PlainRequestHandler : IRequestHandler<PlainRequest>
{
    public ValueTask<Result> HandleAsync(PlainRequest request, CancellationToken cancellationToken) =>
        ValueTask.FromResult(Result.Success);
}

internal sealed class AuditBehavior : IRequestBehavior
{
    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        if (request is IAudited && request.ToString()?.Length > 5)
        {
            throw ShopErrors.Closed();
        }

        return await next.Invoke(request, cancellationToken);
    }
}

// The lambda moves the request into a closure, where it still is the request the behavior was closed over.
internal sealed class DeferredAuditBehavior : IRequestBehavior
{
    [RuntimeAsyncMethodGeneration(false)]
    public async ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        TRequest request,
        RequestNext<TRequest, TResponse> next,
        CancellationToken cancellationToken
    )
        where TRequest : IBaseRequest
        where TResponse : IResultFactory<TResponse>
    {
        Func<bool> check = () => request is IAudited && !cancellationToken.IsCancellationRequested;

        if (request is IAudited && check())
        {
            throw ShopErrors.Closed();
        }

        return await next.Invoke(request, cancellationToken);
    }
}

/// <summary>The endpoints with a call the check cannot follow.</summary>
internal static class UnseenEndpoints
{
    public static void MapReflection(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static () => typeof(Rules).GetMethod(nameof(Rules.List))!.Invoke(null, []));

    public static void MapPropertyInfo(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static () => typeof(Rules).GetProperty(nameof(Rules.Current))!.GetValue(null));

    public static void MapActivator(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static (HttpContext context) =>
            Activator.CreateInstance(context.GetType(), nonPublic: true)
        );

    public static void MapNested(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static (int depth) => Rules.Nest(1, depth));

    public static void MapUnavailable(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static ([FromServices] IUnlisted unlisted) => unlisted.Run());

    public static void MapInlineRequest(IEndpointRouteBuilder app) =>
        app.MapPost("/unseen", static async (bool open, ISender sender) =>
            (await sender.Send(open ? new CloseShop() : (IRequest)new RestartShop())).ToHttpResult()
        );

    public static void MapCapturedDelegate(IEndpointRouteBuilder app) => MapHandler(app, static () => "ok");

    public static void MapHandler(IEndpointRouteBuilder app, Func<string> handler) =>
        app.MapGet("/unseen", () => Rules.Call(handler));

    public static void MapDelegateParameter(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static ([FromServices] Func<string> handler) => handler());

    public static void MapTwo(IEndpointRouteBuilder app)
    {
        app.MapGet("/one", static () => typeof(Rules).GetMethod(nameof(Rules.List))!.Invoke(null, []));
        app.MapGet("/two", static () => typeof(Rules).GetMethod(nameof(Rules.List))!.Invoke(null, []));
    }

    public static void MapDynamic(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static context => ((dynamic)context.Items["shop"]!).Close());

    public static void MapDynamicDelegate(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static context => ((dynamic)context.Items["close"]!)());

    public static void MapMissingImplementation(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static ([FromServices] IMissing missing) => missing.Run());

    public static void MapUnknownCode(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static (HttpContext context) => Rules.Fail(context.TraceIdentifier));

    public static void MapUnknownRequest(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static async (HttpContext context, ISender sender) =>
            (await sender.Send((IRequest)context.Items["request"]!)).ToHttpResult()
        );

    public static void MapUnhandledRequest(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static async (ISender sender) => (await sender.Send(new Unhandled())).ToHttpResult());

    public static void MapStoredDelegate(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static ([FromServices] Hooks hooks) => hooks.OnClose!(1, 2, 3, 4));

    public static void MapStaticDelegate(IEndpointRouteBuilder app) =>
        app.MapGet("/unseen", static () => OnOpen!(1, 2, 3));

    // Startup code sets it, which no endpoint reaches.
    internal static Func<int, int, int, string>? OnOpen { get; set; }

    // Its factory fails, and only an assembly nobody passed could have the implementation.
    internal interface IUnlisted
    {
        string Run();
    }

    internal interface IMissing
    {
        string Run();
    }

    internal sealed record Unhandled : IRequest;

    internal sealed class Hooks
    {
        public Func<int, int, int, int, string>? OnClose { get; set; }
    }
}

public sealed class ShopController : ControllerBase
{
    [HttpGet("/action")]
    public async Task<string> Get()
    {
        await Task.Yield();

        return _Check();
    }

    [HttpGet("/action-declared")]
    [ProducesErrorCode(StatusCodes.Status409Conflict, ShopErrors.Codes.Closed)]
    public string GetDeclared() => _Check();

    private static string _Check() => throw ShopErrors.Closed();
}
