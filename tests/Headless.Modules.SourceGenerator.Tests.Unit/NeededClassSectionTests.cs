// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Tests;

public sealed partial class NeededClassSectionTests : TestBase
{
    /// <summary>Each shape sits on the safe side of one clause of the rule.</summary>
    [Theory]
    [InlineData("public sealed class Pricing;")]
    [InlineData("internal sealed class Pricing;")]
    [InlineData("public class Pricing;")]
    [InlineData("public sealed class Pricing(IClock clock) { public object Now => clock; }")]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public static int Count { get; set; } private const int Max = 1; public object Now => (clock, Max); }"
    )]
    [InlineData("public sealed class Pricing(IClock clock) { private readonly IClock _clock = clock; }")]
    [InlineData("public sealed class Pricing(IClock clock) { private IClock Clock { get; } = clock; }")]
    [InlineData(
        "public sealed class Pricing(IClock clock) { private readonly IClock _clock = Argument.IsNotNull(clock); }"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { private readonly IClock _clock = clock ?? throw new ArgumentNullException(nameof(clock)); }"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock) { _clock = clock; } }"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock) => this._clock = clock; }"
    )]
    [InlineData(
        "public sealed class Pricing { public IClock Clock { get; } public Pricing(IClock clock) { ArgumentNullException.ThrowIfNull(clock); if (clock is null) { throw new InvalidOperationException(); } Clock = clock!; } }"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _a; private readonly IRates _b; public Pricing(IClock a, IRates b) => (_a, _b) = (a, b); }"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock) : this(clock, 0) { } private Pricing(IClock clock, IRates rates) { _clock = clock; } private Pricing(IClock clock, int n) : this(clock, null!) { } }",
        false
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock) : this(clock, clock) { } private Pricing(IClock clock, object _) { _clock = clock; } }"
    )]
    // A static member is one for the application, whatever the lifetime is.
    [InlineData(
        "public sealed class Pricing { private static int _count; private static readonly Dictionary<int, int> _Rates = []; public const int Limit = 3; public int Count => _count++; }"
    )]
    [InlineData(
        "public abstract class Base(IClock clock) { protected IClock Clock { get; } = clock; } public sealed class Pricing(IClock clock) : Base(clock);"
    )]
    [InlineData(
        "public abstract class Base { private readonly IClock _clock; protected Base(IClock clock) { _clock = clock; } } public sealed class Pricing : Base { public Pricing(IClock clock) : base(clock) { } }"
    )]
    [InlineData(
        "public abstract class Base<T>(IClock clock) { protected IClock Clock => clock; } public sealed class Pricing(IClock clock) : Base<int>(clock);"
    )]
    [InlineData("public sealed class Pricing(IEnumerable<IClock> clocks) { public object All => clocks; }")]
    [InlineData(
        "public sealed class Pricing([FromKeyedServices(\"utc\")] IClock clock) { public object Now => clock; }"
    )]
    // The class it takes is judged by itself, so a DbContext or any other class above it decides nothing here.
    [InlineData(
        "public sealed class Pricing(System.Net.Http.HttpMessageInvoker other) { public object Other => other; }"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public object Read() { var now = clock; now = null!; return now; } }"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public event Action Changed { add { } remove { } } public object Now => clock; }"
    )]
    [InlineData(
        "public sealed class Pricing { public object[] Held { get; } = null!; private readonly IClock _clock; public Pricing(IClock clock, IClock other) { if (clock == null || (null == other && other is null)) { throw new InvalidOperationException(); } _clock = clock; } }",
        false
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock, IClock other) { if (clock == null || (null == other && other is null)) { throw new InvalidOperationException(); } _clock = clock; } }"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public void Reset() { (clock, var count) = (null!, 1); } }",
        false
    )]
    [InlineData(
        "public sealed class Pricing { private readonly IClock _clock; public Pricing(IClock clock) { ; System.ArgumentNullException.ThrowIfNull(clock); _clock = clock; } }"
    )]
    [InlineData(
        "public sealed class Pricing { public IClock? Clock { get; set; } public Pricing(IClock clock, Setup setup) { setup.Clock = clock; } } public sealed class Setup { public IClock? Clock; }",
        false
    )]
    public void should_register_a_class_that_holds_only_what_it_was_given(string declaration, bool isSafe = true)
    {
        var driver = _RunHandler(declaration, out var compilation);

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        (_Registered(driver).Count == 1).Should().Be(isSafe);
        GeneratorTestHelper.Reported(driver).Any().Should().Be(!isSafe);
    }

    /// <summary>Each shape sits on the refused side of one clause of the rule.</summary>
    [Theory]
    [InlineData("public abstract class Pricing;", "it is abstract", "'services.AddScoped<Pricing, TheClassToUse>()'")]
    [InlineData(
        "public sealed record Pricing;",
        "it is a record",
        "'services.AddScoped(provider => new Pricing(...))'"
    )]
    [InlineData(
        "public sealed class Pricing : IDisposable { public void Dispose() { } }",
        "it implements IDisposable",
        "'services.AddSingleton<Pricing>()' for one object or 'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing : IAsyncDisposable { public System.Threading.Tasks.ValueTask DisposeAsync() => default; }",
        "it implements IAsyncDisposable",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private Pricing() { } }",
        "it has no public constructor",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing { public Pricing() { } public Pricing(IClock clock) { } }",
        "it has several public constructors",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(string currency) { public string Currency => currency; }",
        "its constructor takes 'string'",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(int digits) { public int Digits => digits; }",
        "its constructor takes 'int'",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(string currency = \"EGP\") { public string Currency => currency; }",
        "its constructor takes 'string'",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(Rate rate) { public object Rate => rate; } public sealed record Rate(int Value);",
        "its constructor takes 'Shop.Rate', which is a record",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(Func<IClock> clock) { public object Now => clock; }",
        "its constructor takes 'System.Func<Shop.IClock>'",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing(Lazy<IClock> clock) { public object Now => clock; }",
        "its constructor takes 'System.Lazy<Shop.IClock>'",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing(IClock[] clocks) { public object All => clocks; }",
        "its constructor takes 'Shop.IClock[]'",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing(IEnumerable<string> names) { public object All => names; }",
        "its constructor takes 'System.Collections.Generic.IEnumerable<string>'",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing(IReadOnlyList<IClock> clocks) { public object All => clocks; }",
        "its constructor takes 'System.Collections.Generic.IReadOnlyList<Shop.IClock>'",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing(System.Net.Http.HttpClient http) { public object Http => http; }",
        "its constructor takes 'System.Net.Http.HttpClient'",
        "'services.AddHttpClient<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing([FromKeyedServices(\"a\")] Rates rates) { public object Rates => rates; } public sealed class Rates;",
        "its constructor takes 'Shop.Rates' under a key",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly Dictionary<int, int> _rates = []; private readonly System.Threading.Lock _lock = new(); }",
        "'_rates' holds something other than a constructor parameter",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private int _count; public int Next() => ++_count; }",
        "its field '_count' can change",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private string? _token; public string Token => _token ??= \"\"; }",
        "its field '_token' can change",
        "AddSingleton"
    )]
    [InlineData(
        "public abstract class Base { private int _count; public int Next() => ++_count; } public sealed class Pricing : Base;",
        "its field '_count' can change",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { public event Action? Changed; public void Raise() => Changed?.Invoke(); }",
        "its event 'Changed' keeps who listens",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { public string Token => field ??= \"\"; }",
        "its property 'Token' can change",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { public string? Token { get; set; } }",
        "its property 'Token' can change",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { public string? Token { get; init; } }",
        "'Token' holds something other than a constructor parameter",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly object _key; public Pricing(IClock clock) : this(new object()) { } private Pricing(object key) { _key = key; } }",
        "its constructor passes another one something other than its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public abstract class Base(object key) { protected object Key => key; } public sealed class Pricing() : Base(new object());",
        "it passes its base class something other than its constructor parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public abstract class Base { private readonly object _key; protected Base(object key) { _key = key; } } public sealed class Pricing : Base { public Pricing() : base(new object()) { } }",
        "its constructor passes another one something other than its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public interface IOptions { event Action Changed; } public sealed class Pricing { public Pricing(IOptions options) { options.Changed += () => { }; } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private static IClock? _clock; public Pricing(IClock clock) { _clock = clock; } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly object _now; public Pricing(IClock clock) { _now = clock.ToString()!; } }",
        "'_now' holds something other than a constructor parameter",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { private readonly object _now; }",
        "'_now' holds something other than a constructor parameter",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { private readonly string _now = clock.ToString()!; }",
        "'_now' holds something other than a constructor parameter",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing(object? clock) { public void Reset() => clock = null; }",
        "its constructor takes 'object?'",
        "new Pricing(...)"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public void Reset() => clock = null!; }",
        "it changes its constructor parameter 'clock'",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing(IClock clock) { public void Reset() => Swap(ref clock); private static void Swap(ref IClock c) => c = null!; }",
        "it changes its constructor parameter 'clock'",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing : System.Net.Http.HttpMessageInvoker { public Pricing(System.Net.Http.HttpMessageHandler h) : base(h) { } }",
        "it implements IDisposable",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing : Random;",
        "its base class 'System.Random' is in another project",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing(IMissing missing) { public object Missing => missing; }",
        "its constructor takes 'IMissing', which the build cannot find at this point",
        "'services.AddScoped<Pricing>()'"
    )]
    [InlineData(
        "public interface IBus { bool TrySubscribe(object o); } public sealed class Pricing { public Pricing(IBus bus) { if (!bus.TrySubscribe(this)) throw new InvalidOperationException(); } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public interface IBus { object Subscribe(object o); } public sealed class Pricing { public Pricing(IBus bus) { Argument.IsNotNull(bus.Subscribe(this)); } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public interface IBus { void Subscribe(object o); } public sealed class Pricing { public Pricing(IBus bus) { Bus = bus; } private IBus Bus { set { value.Subscribe(this); } } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public abstract class Base { protected abstract IClock Clock { set; } } public sealed class Pricing : Base { public Pricing(IClock clock) { Clock = clock; } protected override IClock Clock { set { } } }",
        "its constructor does more than keep its parameters",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { public void Save() { lock (this) { } } }",
        "it locks itself, so its callers must share one object",
        "AddSingleton"
    )]
    [InlineData(
        "public sealed class Pricing { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] public void Save() { } }",
        "it locks itself, so its callers must share one object",
        "AddSingleton"
    )]
    public void should_report_a_class_that_is_not_safe_to_register(string declaration, string reason, string line)
    {
        var driver = _RunHandler(declaration, out _);

        var message = GeneratorTestHelper.Reported(driver).Should().ContainSingle().Which;
        message
            .Should()
            .StartWith(
                "HA018 Pricing: The class 'Shop.Pricing' is needed by 'Shop.PlaceHandler' and nothing registers it"
            )
            .And.Contain(reason)
            .And.Contain(line);
        _Registered(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "public sealed class Outer { public sealed class Pricing; @Handler(Pricing pricing) }",
        "global::Shop.Outer.Pricing"
    )]
    [InlineData(
        "public sealed class Pricing<T>; @Handler(Pricing<int> pricing)",
        null,
        "it is generic, with 'services.AddScoped(typeof(Pricing<>))'"
    )]
    [InlineData(
        "public sealed class Outer<T> { public sealed class Pricing; } @Handler(Outer<int>.Pricing pricing)",
        null,
        "it is generic, with 'services.AddScoped(typeof(Outer<>.Pricing))'"
    )]
    [InlineData(
        "public sealed class Outer { private sealed class Pricing; @Private(Pricing pricing) }",
        null,
        "generated code cannot name a private"
    )]
    public void should_judge_a_nested_or_generic_class(string declaration, string? registered, string? reason = null)
    {
        var driver = _Run(
            declaration
                .Replace("@Handler", "public sealed class PlaceHandler", StringComparison.Ordinal)
                .Replace("@Private", "internal sealed class PlaceHandler", StringComparison.Ordinal)
                .Replace(
                    "pricing)",
                    "pricing) : IRequestHandler<Place> { public ValueTask Handle(Place request, CancellationToken token) => default; }",
                    StringComparison.Ordinal
                ) + "public sealed record Place : IRequest;",
            out _
        );

        _Registered(driver).Should().Equal(registered is null ? [] : [registered]);

        if (reason is not null)
        {
            GeneratorTestHelper
                .Reported(driver)
                .Should()
                .ContainSingle(message => message.StartsWith("HA018", StringComparison.Ordinal))
                .Which.Replace("; register it with the lifetime it needs", "", StringComparison.Ordinal)
                .Should()
                .Contain(reason);
        }
    }

    /// <summary>Every role whose classes the container constructs leads to the classes they need.</summary>
    [Theory]
    [InlineData(
        "public sealed class R(Pricing p) : IRequestHandler<Place> { public ValueTask Handle(Place r, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IRequestHandler<Ask, int> { public ValueTask<int> Handle(Ask r, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IRequestBehavior { public ValueTask<TResponse> Handle<TRequest, TResponse>(TRequest request, RequestNext<TRequest, TResponse> next, CancellationToken cancellationToken) where TRequest : IBaseRequest => default; }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IDomainEventHandler<Placed> { public ValueTask HandleAsync(EventContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed class R<T>(Pricing p) : IDomainEventHandler<T> where T : class { public ValueTask HandleAsync(EventContext<T> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "[Job(\"r\")] public sealed class R(Pricing p) : IJob { public ValueTask ExecuteAsync(JobContext c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IJobScheduleMiddleware { public Task InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IJobExecuteMiddleware { public Task InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t); }"
    )]
    [InlineData(
        "[BusConsumer(\"shop.r\")] public sealed class R(Pricing p) : IConsume<Placed> { public ValueTask ConsumeAsync(ConsumeContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "[QueueConsumer(\"shop.r\")] public sealed class R(Pricing p) : IConsumeBatch<Placed> { public ValueTask ConsumeAsync(ConsumeBatchContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "[QueueConsumer(\"shop.r\")] public sealed class R(Pricing p) : IRespond<Placed, Placed> { public ValueTask<Placed> RespondAsync(ConsumeContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData("public sealed class R(Pricing p) : AbstractValidator<Placed>;")]
    [InlineData("public static class R { public static string Get([FromServices] Pricing p) => \"\"; }")]
    [InlineData(
        "public static class R { public static object Map() => (Func<Pricing, string>)(([FromServices] Pricing p) => \"\"); }"
    )]
    public void should_register_what_a_class_of_every_role_needs(string role)
    {
        var driver = _Run(role + _Types + "public sealed class Pricing;", out _);

        _Registered(driver).Should().Equal("global::Shop.Pricing");
        GeneratorTestHelper
            .Facts(driver, "service")
            .Should()
            .Equal("[assembly: global::Headless.Hosting.ModuleFact(\"service\", typeof(global::Shop.Pricing))]");
    }

    [Theory]
    [InlineData("Permission", "Permissions")]
    [InlineData("Setting", "Settings")]
    [InlineData("Feature", "Features")]
    public void should_ask_for_a_singleton_when_a_definition_provider_needs_the_class(string family, string package)
    {
        // The provider is a singleton, and a scoped class in it fails the start of the host.
        var driver = _Run(
            $$"""
            public sealed class P(Pricing p) : Headless.{{package}}.I{{family}}DefinitionProvider
            {
                public void Define(Headless.{{package}}.I{{family}}DefinitionContext context) { }
            }
            public sealed class R(Pricing p) : AbstractValidator<Placed>;
            """
                + _Types
                + "public sealed class Pricing;",
            out _
        );

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("'Shop.P' is a singleton, which can take no scoped class")
            .And.EndWith("with 'services.AddSingleton<Pricing>()'");
        _Registered(driver).Should().BeEmpty();
    }

    /// <summary>What keeps the container from constructing a scoped object keeps it from doing so for a singleton.</summary>
    [Theory]
    [InlineData("public abstract class Pricing;", "'services.AddSingleton<Pricing, TheClassToUse>()'")]
    [InlineData(
        "public sealed class Pricing(string name) { public string Name => name; }",
        "'services.AddSingleton(provider => new Pricing(...))'"
    )]
    [InlineData(
        "public sealed class Pricing { private int _count; public int Next() => ++_count; }",
        "'services.AddSingleton<Pricing>()'"
    )]
    public void should_suggest_a_singleton_line_that_works(string declaration, string line)
    {
        var driver = _Run(
            "public sealed class P(Pricing p) : Headless.Settings.ISettingDefinitionProvider { public void Define(Headless.Settings.ISettingDefinitionContext context) { } }"
                + declaration,
            out _
        );

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("'Shop.P' is a singleton")
            .And.EndWith("with " + line);
    }

    [Theory]
    [InlineData("services.AddSingleton<IRequestBehavior, R>();", false)]
    [InlineData("services.AddScoped<IRequestBehavior, R>();", true)]
    public void should_follow_the_lifetime_of_a_behavior_that_is_registered_by_hand(
        string registration,
        bool isRegistered
    )
    {
        var driver = _Run(
            "public sealed class R(Pricing p) : IRequestBehavior { public ValueTask<TResponse> Handle<TRequest, TResponse>(TRequest request, RequestNext<TRequest, TResponse> next, CancellationToken cancellationToken) where TRequest : IBaseRequest => default; }"
                + "public sealed class Pricing;"
                + _Setup(registration),
            out _
        );

        _Registered(driver).Should().HaveCount(isRegistered ? 1 : 0);
        GeneratorTestHelper.Reported(driver).Should().HaveCount(isRegistered ? 0 : 1);
    }

    [Theory]
    [InlineData(
        "public sealed class R(Pricing p) : IJobScheduleMiddleware { public Task InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); }"
    )]
    [InlineData(
        "public sealed class R(Pricing p) : IJobExecuteMiddleware { public Task InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t); }"
    )]
    public void should_ask_for_a_singleton_when_a_job_middleware_registered_as_a_singleton_needs_the_class(
        string middleware
    )
    {
        // The application registers the middleware itself, so its line decides the lifetime.
        var driver = _Run(middleware + "public sealed class Pricing;" + _Setup("services.AddSingleton<R>();"), out _);

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("'Shop.R' is a singleton, which can take no scoped class")
            .And.EndWith("with 'services.AddSingleton<Pricing>()'");
        _Registered(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData("[assembly: JobScheduleMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>]", "[JobExecuteMiddleware<Audit>]")]
    [InlineData("", "[JobScheduleMiddleware<Audit>]")]
    [InlineData("[assembly: JobScheduleMiddleware<Shop.Audit>, JobExecuteMiddleware<Shop.Audit>]")]
    [InlineData("[assembly: JobExecuteMiddleware<Shop.Audit>, JobExecuteMiddleware<Shop.Audit>(Priority = 5)]")]
    public void should_register_a_job_middleware_once_when_an_attribute_names_it(string onAssembly, string onJob = "")
    {
        var driver = _RunMiddleware(
            onAssembly,
            _Audit("") + "public sealed class Pricing;",
            out var compilation,
            onJob
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Audit", "global::Shop.Pricing");
    }

    [Theory]
    [InlineData("services.AddSingleton<Audit>();")]
    [InlineData("services.AddTransient<Audit>();")]
    [InlineData("services.AddScoped(provider => new Audit(null!));")]
    public void should_leave_a_job_middleware_to_a_registration_written_by_hand(string registration)
    {
        // The counter breaks the rule, so a class that nobody registers would be reported here.
        var driver = _RunMiddleware(
            "[assembly: JobExecuteMiddleware<Shop.Audit>]",
            _Audit("private int _count; public int Next() => ++_count;")
                + "public sealed class Pricing;"
                + _Setup(registration + " services.AddSingleton<Pricing>();"),
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_report_a_job_middleware_that_is_not_safe_to_register()
    {
        var driver = _RunMiddleware(
            "[assembly: JobExecuteMiddleware<Shop.Audit>]",
            _Audit("private int _count; public int Next() => ++_count;") + "public sealed class Pricing;",
            out _
        );

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith(
                "HA018 Audit: The class 'Shop.Audit' is needed by '[JobExecuteMiddleware<Shop.Audit>]' and nothing"
            )
            .And.EndWith(
                "with 'services.AddSingleton<Audit>()' for one object or 'services.AddScoped<Audit>()' for one in each request"
            );
        _Registered(driver).Should().Equal("global::Shop.Pricing");
    }

    [Theory]
    [InlineData(
        "Shop.Hidden.Audit",
        "public static class Hidden { private sealed class Audit : IJobExecuteMiddleware { private int _count; public Task InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) { _count++; return n(t); } } }",
        "HF"
    )]
    [InlineData("Shop.Audit", "public sealed class Audit { private int _count; public int Next() => ++_count; }")]
    [InlineData("Shop.IAudit", "public interface IAudit : IJobExecuteMiddleware;")]
    public void should_add_no_message_when_an_attribute_names_no_class_that_can_be_registered(
        string middleware,
        string declaration,
        string? reported = null
    )
    {
        // A Jobs rule rejects the first and the compiler the second. Which class answers an interface is the choice of the
        // application.
        var driver = _RunMiddleware($"[assembly: JobExecuteMiddleware<{middleware}>]", declaration, out _);

        GeneratorTestHelper
            .Reported(driver)
            .Select(message => message[..2])
            .Should()
            .Equal(reported is null ? [] : [reported]);
        _Registered(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_not_register_or_report_a_job_middleware_of_another_project()
    {
        // given - the counter makes it one that this project would report
        GeneratorTestHelper.Run(
            GeneratorTestHelper.CreateCompilation(
                "Auditing",
                [
                    (
                        "auditing.cs",
                        _Usings
                            + "namespace Auditing; public sealed class Pricing;"
                            + _Audit("private int _count; public int Next() => ++_count;")
                    ),
                ]
            ),
            out var auditing
        );
        using var stream = new MemoryStream();
        auditing.Emit(stream, cancellationToken: AbortToken).Success.Should().BeTrue();
        stream.Position = 0;
        var shop = GeneratorTestHelper
            .CreateCompilation("Shop", [("shop.cs", _Usings + "[assembly: JobExecuteMiddleware<Auditing.Audit>]")])
            .AddReferences(MetadataReference.CreateFromStream(stream));

        // when
        var driver = GeneratorTestHelper.Run(shop, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_leave_a_job_middleware_that_only_a_tune_names()
    {
        var driver = _RunMiddleware(
            "",
            _Audit("")
                + "public sealed class Pricing; public static class Setup { public static void Tune(JobsContributionBuilder jobs) => jobs.Tune(\"shop.close\", job => job.UseExecuteMiddleware<Audit>()); }",
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Pricing");
    }

    [Fact]
    public void should_register_a_job_middleware_that_another_class_takes()
    {
        // The container holds a middleware as itself, so this is no class that is held only for its role.
        var driver = _RunHandler(
            _Audit("").Replace("Audit(Pricing pricing)", "Pricing", StringComparison.Ordinal),
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Pricing");
    }

    [Fact]
    public void should_register_a_class_that_only_another_plain_class_needs()
    {
        var driver = _RunHandler(
            """
            public sealed class Pricing(Rates rates) { public object Rates => rates; }
            public sealed class Rates(Tables tables) { public object Tables => tables; }
            public sealed class Tables(Pricing? pricing = null) { public object? Pricing => pricing; }
            public sealed class Unused;
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Pricing", "global::Shop.Rates", "global::Shop.Tables");
    }

    [Fact]
    public void should_judge_each_class_by_itself()
    {
        // Pricing holds only what it was given. That Counter counts is a fact about Counter.
        var driver = _RunHandler(
            """
            public sealed class Pricing(Counter counter) { public object Counter => counter; }
            public sealed class Counter { private int _count; public int Next() => ++_count; }
            """,
            out _
        );

        _Registered(driver).Should().Equal("global::Shop.Pricing");
        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA018 Counter: The class 'Shop.Counter' is needed by 'Shop.Pricing'");
    }

    [Theory]
    [InlineData("services.AddScoped<Pricing>();")]
    [InlineData("services.TryAddSingleton<Pricing>();")]
    [InlineData("services.AddScoped(typeof(Pricing));")]
    [InlineData("services.Add(ServiceDescriptor.Scoped<Pricing, Pricing>());")]
    [InlineData("services.AddSingleton(new Pricing());")]
    [InlineData("services.AddSingleton(_ => new Pricing());")]
    [InlineData("services.AddSingleton(_ => Create());")]
    [InlineData("services.AddSingleton(Create());")]
    [InlineData("Func<IServiceProvider, Pricing> make = _ => Create(); services.AddSingleton(make);")]
    [InlineData("services.AddFeature<Pricing>();")]
    public void should_leave_a_class_to_a_registration_written_by_hand(string registration)
    {
        // The counter would be reported if nothing registered it.
        var driver = _RunHandler(
            "public interface IPricing; public sealed class Pricing : IPricing { private int _count; public int Next() => ++_count; }"
                + _Setup(registration),
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().BeEmpty();
    }

    /// <summary>The place of a registration decides which names it can use, and every place finds the class.</summary>
    [Theory]
    [InlineData(
        "public static class Setup { extension(IServiceCollection services) { public void AddShop() => services.AddSingleton(_ => new Pricing()); } }"
    )]
    [InlineData(
        "public static class Setup { public static class Pricings { public static void Add(IServiceCollection services) => services.AddSingleton(_ => new global::Shop.Pricing()); } }"
    )]
    [InlineData(
        "public record Setup(IServiceCollection All) : Base(All.AddSingleton(_ => new Pricing())); public record Base(object Value);"
    )]
    public void should_find_a_registration_wherever_it_is_written(string setup)
    {
        var driver = _RunHandler(
            "public sealed class Pricing { private int _count; public int Next() => ++_count; }" + setup,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().BeEmpty();
    }

    /// <summary>A constructor that takes the class does not get what is registered for an interface.</summary>
    [Theory]
    [InlineData("services.AddScoped<IPricing, Pricing>();")]
    [InlineData("services.Add(new ServiceDescriptor(typeof(IPricing), typeof(Pricing), ServiceLifetime.Scoped));")]
    [InlineData("services.AddSingleton<IPricing>(new Pricing());")]
    [InlineData("services.AddSingleton<IPricing>(static _ => { var pricing = new Pricing(); return pricing; });")]
    [InlineData("services.AddSingleton<IPricing>(_ => { Pricing pricing = new(); return pricing; });")]
    [InlineData("services.AddSingleton<IPricing>(_ => Environment.ProcessorCount > 1 ? new Pricing() : null!);")]
    [InlineData("services.AddSingleton<IPricing>(p => ActivatorUtilities.CreateInstance<Pricing>(p));")]
    [InlineData("services.AddSingleton<IPricing>(_ => Create());")]
    [InlineData("services.AddSingleton<IPricing>(_ => (IPricing)(Create() ?? new Pricing()));")]
    [InlineData(
        "services.AddSingleton<IPricing>(_ => Environment.ProcessorCount switch { 1 => new Pricing()!, _ => null! });"
    )]
    [InlineData("var pricing = Create(); services.AddSingleton<IPricing>(pricing);")]
    public void should_report_a_class_that_is_registered_only_behind_another_service(string registration)
    {
        // Pricing qualifies, but a second object of it beside the one of the project is no decision of the module.
        var driver = _RunHandler(
            "public interface IPricing; public sealed class Pricing : IPricing;" + _Setup(registration),
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith("HA018 Pricing: The class 'Shop.Pricing' is needed by 'Shop.PlaceHandler'")
            .And.Contain("a registration holds it only behind another service")
            .And.EndWith("with 'services.AddScoped<Pricing>()'");
        _Registered(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "public sealed class Pricing : IRequestHandler<Ask, int> { public ValueTask<int> Handle(Ask r, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed record Placed; public sealed class Pricing : IDomainEventHandler<Placed> { public ValueTask HandleAsync(EventContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public sealed record Placed; [BusConsumer(\"shop.p\")] public sealed class Pricing : IConsume<Placed> { public ValueTask ConsumeAsync(ConsumeContext<Placed> c, CancellationToken t) => default; }"
    )]
    [InlineData(
        "[Job(\"shop.p\")] public sealed class Pricing : IJob { public ValueTask ExecuteAsync(JobContext c, CancellationToken t) => default; }"
    )]
    public void should_report_a_needed_class_that_is_registered_only_for_its_role(string declaration)
    {
        var driver = _RunHandler("public sealed record Ask : IRequest<int>;" + declaration, out _);

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("the module registers it only for its role")
            .And.EndWith("with 'services.AddScoped<Pricing>()'");
    }

    [Fact]
    public void should_register_a_class_that_a_call_nobody_can_read_may_register()
    {
        // If the call does register it, the line of the module gives way when the application starts.
        var driver = _RunHandler("public sealed class Pricing;" + _Setup("services.AddFeature<Pricing>();"), out _);

        _Registered(driver).Should().Equal("global::Shop.Pricing");
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_register_a_class_whose_namespace_has_a_keyword()
    {
        var driver = GeneratorTestHelper.Run(
            _Usings
                + "namespace Shop.@event; public sealed class Pricing; public sealed record Place : IRequest; public sealed class PlaceHandler(Pricing pricing) : IRequestHandler<Place> { public ValueTask Handle(Place r, CancellationToken t) => default; }",
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.@event.Pricing");
    }

    [Theory]
    // It uses a registration, or answers a question that no constructor asks, or names the assembly.
    [InlineData("services.AddScoped<IPricing>(p => p.GetRequiredService<Pricing>());")]
    [InlineData("services.AddKeyedScoped<Pricing>(\"a\");")]
    [InlineData("services.AddFromAssemblyContaining<Pricing>();")]
    [InlineData("new List<Type>().Add(typeof(Pricing));")]
    public void should_not_take_another_call_for_a_registration(string registration)
    {
        var driver = _RunHandler(
            "public interface IPricing; public sealed class Pricing : IPricing;" + _Setup(registration),
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Pricing");
    }

    [Theory]
    [InlineData("services.AddScoped<Pricing>();", true)]
    [InlineData("services.AddTransient<Pricing>();", true)]
    [InlineData("services.Add(new ServiceDescriptor(typeof(Pricing), typeof(Pricing), ServiceLifetime.Scoped));", true)]
    [InlineData(
        "services.Add(new ServiceDescriptor(typeof(Pricing), typeof(Pricing), Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped));",
        true
    )]
    [InlineData(
        "services.Add(new ServiceDescriptor(typeof(Pricing), typeof(Pricing), global::Microsoft.Extensions.DependencyInjection.ServiceLifetime.Scoped));",
        true
    )]
    // A scoped class cannot go into a singleton, and only the factory knows what it passes.
    [InlineData("services.AddSingleton<Pricing>();", false)]
    [InlineData("services.AddScoped(_ => new Pricing(null!));", false)]
    public void should_follow_a_class_that_the_container_constructs_for_a_hand_registration(
        string registration,
        bool isFollowed
    )
    {
        var driver = _RunHandler(
            "public sealed class Pricing(Rates rates) { public object Rates => rates; } public sealed class Rates;"
                + _Setup(registration),
            out _
        );

        _Registered(driver).Should().Equal(isFollowed ? ["global::Shop.Rates"] : []);
    }

    /// <summary>A scoped class that a singleton takes would live as long as the singleton.</summary>
    [Theory]
    [InlineData("Pricing pricing", "services.AddSingleton<Pricing>();", "Rates", "Pricing")]
    // The handler alone would have the module register the class as scoped.
    [InlineData("Rates rates, Pricing pricing", "services.AddSingleton<Pricing>();", "Rates", "Pricing")]
    [InlineData("Shelf shelf", "services.AddSingleton<Pricing>();", "Rates", "Pricing")]
    [InlineData(
        "Pricing pricing",
        "services.AddSingleton<Pricing>(); services.AddSingleton<Rates>();",
        "Table",
        "Rates"
    )]
    public void should_ask_for_a_singleton_when_a_singleton_registered_by_hand_needs_the_class(
        string handlerTakes,
        string registrations,
        string reported,
        string neededBy
    )
    {
        var driver = _RunHandler(_Chain + _Setup(registrations), out _, handlerTakes);

        _ShouldAskForSingleton(driver, reported, neededBy);
    }

    [Fact]
    public void should_ask_for_the_next_singleton_after_the_one_that_a_definition_provider_takes()
    {
        var driver = _Run(
            "public sealed class P(Pricing p) : Headless.Settings.ISettingDefinitionProvider { public void Define(Headless.Settings.ISettingDefinitionContext context) { } }"
                + _Chain
                + _Setup("services.AddSingleton<Pricing>();"),
            out _
        );

        _ShouldAskForSingleton(driver, "Rates", "Pricing");
    }

    private const string _Chain =
        "public sealed class Shelf(Pricing pricing) { public object Pricing => pricing; } public sealed class Pricing(Rates rates) { public object Rates => rates; } public sealed class Rates(Table table) { public object Table => table; } public sealed class Table;";

    private static void _ShouldAskForSingleton(GeneratorDriver driver, string className, string neededBy)
    {
        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .StartWith($"HA018 {className}: ")
            .And.Contain($"'Shop.{neededBy}' is a singleton, which can take no scoped class")
            .And.EndWith($"with 'services.AddSingleton<{className}>()'");
        _Registered(driver).Should().NotContain(["global::Shop.Rates", "global::Shop.Table"]);
    }

    /// <summary>The generator runs on code that does not compile yet, and it must come to an end there.</summary>
    [Theory]
    [InlineData("public Pricing(IClock clock) : this(clock) { }")]
    [InlineData(
        "public Pricing(IClock clock) : this(clock, clock) { } private Pricing(IClock a, IClock b) : this(a) { }"
    )]
    public void should_stop_at_constructors_that_call_each_other(string constructors)
    {
        var driver = _RunHandler($"public sealed class Pricing {{ {constructors} }}", out _);

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .ContainSingle()
            .Which.Should()
            .Contain("the build cannot tell which of its constructors runs");
        _Registered(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_not_register_or_report_a_class_of_another_project()
    {
        // given - the private field of Counter is invisible here, and its own project has a module that can judge it
        GeneratorTestHelper.Run(
            GeneratorTestHelper.CreateCompilation(
                "Rates",
                [
                    (
                        "rates.cs",
                        _Usings
                            + "namespace Rates; public sealed class Table; public sealed class Counter { private int _count; public int Next() => ++_count; }"
                            + "public sealed record Asked : IRequest; public sealed class Asks(Table table) : IRequestHandler<Asked> { public ValueTask Handle(Asked r, CancellationToken t) => default; }"
                    ),
                ]
            ),
            out var rates
        );
        using var stream = new MemoryStream();
        rates.Emit(stream, cancellationToken: AbortToken).Success.Should().BeTrue();
        stream.Position = 0;
        var shop = GeneratorTestHelper
            .CreateCompilation(
                "Shop",
                [
                    (
                        "shop.cs",
                        _Usings
                            + "namespace Shop; public sealed record Place : IRequest; public sealed class PlaceHandler(Rates.Table table, Rates.Counter counter, Own own) : IRequestHandler<Place> { public ValueTask Handle(Place r, CancellationToken t) => default; } public sealed class Own(Rates.Table table) { public object Table => table; }"
                    ),
                ]
            )
            .AddReferences(MetadataReference.CreateFromStream(stream));

        // when
        var driver = GeneratorTestHelper.Run(shop, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Equal("global::Shop.Own");
    }

    [Theory]
    [InlineData("Microsoft.EntityFrameworkCore", false)]
    [InlineData("Orders.Storage", true)]
    public void should_leave_a_db_context_to_the_call_that_registers_it(string @namespace, bool isReported)
    {
        // given - AddDbContext runs in the project that knows the database, which this build does not see
        var compilation = GeneratorTestHelper.CreateCompilation(
            "Shop",
            [
                (
                    "context.cs",
                    $"namespace {@namespace}; public abstract class DbContext : System.IDisposable {{ public void Dispose() {{ }} }}"
                ),
                (
                    "shop.cs",
                    _Usings
                        + $"namespace Shop; public abstract class Store : {@namespace}.DbContext; public sealed class ShopStore : Store;"
                        + "public sealed record Place : IRequest; public sealed class PlaceHandler(ShopStore store) : IRequestHandler<Place> { public ValueTask Handle(Place r, CancellationToken t) => default; }"
                        + "public sealed class P(ShopStore store) : Headless.Permissions.IPermissionDefinitionProvider { public void Define(Headless.Permissions.IPermissionDefinitionContext context) { } }"
                        + "public sealed class PlaceRules(ShopStore store) : AbstractValidator<Place>;"
                ),
            ]
        );

        // when
        var driver = GeneratorTestHelper.Run(compilation, out var output);

        // then
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.Reported(driver).Should().HaveCount(isReported ? 1 : 0);
        _Registered(driver).Should().BeEmpty();
    }

    [Theory]
    // Which constructor runs depends on what the container holds.
    [InlineData(
        "public sealed class R : IRequestHandler<Place> { public R() { } public R(Pricing p) { } public ValueTask Handle(Place r, CancellationToken t) => default; }"
    )]
    [InlineData(
        "public abstract class R(Pricing p) : IRequestHandler<Place> { public ValueTask Handle(Place r, CancellationToken t) => default; }"
    )]
    [InlineData("public sealed class R(Pricing p, string name) : AbstractValidator<Placed>;")]
    [InlineData("public sealed class R([FromKeyedServices(\"a\")] Pricing p) : AbstractValidator<Placed>;")]
    [InlineData("public sealed class R(Pricing? p = null) : AbstractValidator<Placed>;")]
    public void should_decide_nothing_when_the_class_may_not_be_needed(string role)
    {
        var driver = _Run(role + _Types + "public abstract class Pricing;", out _);

        GeneratorTestHelper
            .Reported(driver)
            .Should()
            .NotContain(message => message.StartsWith("HA018", StringComparison.Ordinal));
        GeneratorTestHelper.HintNames(driver).Should().NotContain("AppModule.NeededClasses.g.cs");
    }

    [Fact]
    public void should_not_take_a_class_with_a_role_for_a_plain_one()
    {
        // The validator section registers Rules as itself, with the lifetime a validator has.
        var driver = _RunHandler(
            "public sealed class Pricing(Rules rules) { public object Rules => rules; } public sealed class Rules : AbstractValidator<Place>;",
            out _
        );

        _Registered(driver).Should().Equal("global::Shop.Pricing");
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_report_as_a_warning()
    {
        var driver = _RunHandler("public abstract class Pricing;", out _);

        driver
            .GetRunResult()
            .Diagnostics.Should()
            .ContainSingle()
            .Which.Severity.Should()
            .Be(DiagnosticSeverity.Warning);
    }

    private const string _Usings = """
        using System;
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using FluentValidation;
        using Headless.Checks;
        using Headless.Domain;
        using Headless.Jobs;
        using Headless.Mediator;
        using Headless.Messaging;
        using Microsoft.AspNetCore.Mvc;
        using Microsoft.Extensions.DependencyInjection;
        using Microsoft.Extensions.DependencyInjection.Extensions;

        """;

    private const string _Types = """
        public sealed record Place : IRequest;
        public sealed record Ask : IRequest<int>;
        public sealed record Placed;

        """;

    private static string _Setup(string registration) =>
        "public static class Setup { public static void Add(IServiceCollection services) { "
        + registration
        + " } private static Pricing Create() => null!; public static void AddFeature<T>(this IServiceCollection services) { } public static void AddFromAssemblyContaining<T>(this IServiceCollection services) { } }";

    private static string _Audit(string members) =>
        "public sealed class Audit(Pricing pricing) : IJobScheduleMiddleware, IJobExecuteMiddleware { "
        + members
        + " public Task InvokeAsync(JobScheduleContext c, JobScheduleNext n, CancellationToken t) => n(t); public Task InvokeAsync(JobExecuteContext c, JobExecuteNext n, CancellationToken t) => n(t); }";

    private static GeneratorDriver _RunMiddleware(
        string onAssembly,
        string declaration,
        out ImmutableArray<Diagnostic> compilation,
        string onJob = ""
    ) =>
        GeneratorTestHelper.Run(
            _Usings
                + onAssembly
                + " namespace Shop; "
                + onJob
                + "[Job(\"shop.close\")] public sealed class CloseShop : IJob { public ValueTask ExecuteAsync(JobContext c, CancellationToken t) => default; } "
                + declaration,
            out compilation
        );

    private static GeneratorDriver _RunHandler(
        string declaration,
        out ImmutableArray<Diagnostic> compilation,
        string takes = "Pricing pricing"
    ) =>
        _Run(
            $"public interface IClock; public interface IRates; public sealed record Place : IRequest; internal sealed class PlaceHandler({takes}) : IRequestHandler<Place> {{ public ValueTask Handle(Place request, CancellationToken token) => default; }} "
                + declaration,
            out compilation
        );

    private static GeneratorDriver _Run(string declaration, out ImmutableArray<Diagnostic> compilation) =>
        GeneratorTestHelper.Run(_Usings + "namespace Shop; " + declaration, out compilation);

    private static List<string> _Registered(GeneratorDriver driver) =>
        GeneratorTestHelper.HintNames(driver).Contains("AppModule.NeededClasses.g.cs", StringComparer.Ordinal)
            ?
            [
                .. _Registration
                    .Matches(GeneratorTestHelper.Source(driver, "AppModule.NeededClasses.g.cs"))
                    .Select(match => match.Groups["type"].Value),
            ]
            : [];

    [GeneratedRegex(
        @"ServiceDescriptor\.Scoped<(?<type>.+), \k<type>>\(\)",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Registration { get; }
}
