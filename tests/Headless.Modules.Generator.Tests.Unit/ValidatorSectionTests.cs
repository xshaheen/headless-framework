// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed partial class ValidatorSectionTests : TestBase
{
    private const string _OrderSingleton =
        "Singleton global::FluentValidation.IValidator<global::Shop.Order>, global::Shop.V";
    private const string _OrderScoped =
        "Scoped global::FluentValidation.IValidator<global::Shop.Order>, global::Shop.V";

    [Theory]
    [InlineData("public sealed class V : AbstractValidator<Order>;", _OrderSingleton)]
    [InlineData(
        "internal sealed class V : AbstractValidator<Order> { public V() { RuleFor(x => x.Id); } }",
        _OrderSingleton
    )]
    [InlineData("public sealed class V(IClock clock) : AbstractValidator<Order>;", _OrderScoped)]
    // The container calls the constructor with the most parameters it can supply.
    [InlineData(
        "public sealed class V : AbstractValidator<Order> { public V() { } public V(IClock clock) { } }",
        _OrderScoped
    )]
    [InlineData("public sealed class V(bool isStrict = false) : AbstractValidator<Order>;", _OrderScoped)]
    [InlineData(
        "public sealed class V([FromKeyedServices(\"id\")] string id) : AbstractValidator<Order>;",
        _OrderScoped
    )]
    [InlineData(
        "public abstract class Base<T> : AbstractValidator<T>; public sealed class V : Base<Order>;",
        _OrderSingleton
    )]
    public void should_register_a_validator_as_a_singleton_only_when_it_takes_nothing(
        string declaration,
        string expected
    )
    {
        var driver = _Run(declaration, out var compilation);

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver).Should().Equal(expected);
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_register_every_validator_of_one_type_and_every_type_of_one_validator()
    {
        var driver = _Run(
            """
            public sealed class B : AbstractValidator<Order>;
            public sealed class A : AbstractValidator<Order>;
            public sealed class Both : AbstractValidator<Order>, IValidator<Place>
            {
                public ValidationResult Validate(Place instance) => new();
                public Task<ValidationResult> ValidateAsync(Place instance, CancellationToken token = default) => Task.FromResult(new ValidationResult());
            }
            """,
            out var compilation
        );

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Equal(
                "Singleton global::FluentValidation.IValidator<global::Shop.Order>, global::Shop.A",
                "Singleton global::FluentValidation.IValidator<global::Shop.Order>, global::Shop.B",
                "Singleton global::FluentValidation.IValidator<global::Shop.Order>, global::Shop.Both",
                "Singleton global::FluentValidation.IValidator<global::Shop.Place>, global::Shop.Both"
            );
        GeneratorTestHelper
            .Facts(driver, "validator")
            .Should()
            .HaveCount(4)
            .And.Contain(
                "[assembly: global::Headless.Hosting.ModuleFact(\"validator\", typeof(global::Shop.A), Related = typeof(global::Shop.Order))]"
            );
    }

    [Theory]
    [InlineData("public abstract class V : AbstractValidator<Order>;")]
    [InlineData("public class V<T> : AbstractValidator<T>;")]
    [InlineData("public class V<T> : AbstractValidator<Order>;")]
    // The container cannot choose the validator that a decorator wraps.
    [InlineData("public sealed class V(IValidator<Order> inner) : AbstractValidator<Order>;")]
    [InlineData(
        "public sealed class V(System.Collections.Generic.IEnumerable<IValidator<Order>> all) : AbstractValidator<Order>;"
    )]
    // The validator of the whole makes the one of a part, so nothing is missing.
    [InlineData("public sealed class V(string currency) : AbstractValidator<Order>;")]
    [InlineData("public static class Feature { private sealed class V : AbstractValidator<Order>; }")]
    [InlineData("public sealed class V : AbstractValidator<Order> { private V() { } }")]
    [InlineData("public class V<T> : AbstractValidator<Place>;")]
    public void should_leave_out_a_class_that_is_not_a_validator_by_itself(string declaration)
    {
        var driver = _Run(declaration, out var compilation);

        GeneratorTestHelper.Errors(compilation).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Theory]
    [InlineData(
        "public static class Feature { private sealed class V : AbstractValidator<Place>; }",
        "HA019 V: The class 'Shop.Feature.V' is not registered, so a send of 'Shop.Place' does not run it: generated code cannot name 'Shop.Feature.V'; change that, or register the class by hand, with 'services.AddScoped<IValidator<Place>>(provider => new V(...))'"
    )]
    [InlineData(
        "public sealed class V(string currency) : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: its constructor takes 'string', which is a value and not a service;"
    )]
    [InlineData(
        "public sealed class V : AbstractValidator<Place> { internal V() { } }",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it has no public constructor;"
    )]
    [InlineData(
        "public sealed record Import<T> : IRequest; public sealed class V(int limit) : AbstractValidator<Import<Place>>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Import<Shop.Place>' does not run it: its constructor takes 'int', which is a value and not a service; change that, or register the class by hand, with 'services.AddScoped<IValidator<Shop.Import<Shop.Place>>>(provider => new V(...))'"
    )]
    [InlineData(
        "public sealed class V(IValidator<Place> inner) : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it takes another validator of the same type, and both would run;"
    )]
    [InlineData(
        "public sealed class V(Inner inner) : AbstractValidator<Place>; public sealed class Inner : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it takes another validator of the same type, and both would run;"
    )]
    [InlineData(
        "public sealed class V(System.Collections.Generic.IEnumerable<IValidator<Place>> all) : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it takes another validator of the same type, and both would run;"
    )]
    [InlineData(
        "public sealed class V(IValidator<Place>[] all) : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it takes another validator of the same type, and both would run;"
    )]
    [InlineData(
        "public sealed class V(params IValidator<Place>[] all) : AbstractValidator<Place>;",
        "HA019 V: The class 'Shop.V' is not registered, so a send of 'Shop.Place' does not run it: it takes another validator of the same type, and both would run;"
    )]
    public void should_report_a_validator_of_a_request_that_it_cannot_register(string declaration, string message)
    {
        var driver = _Run(declaration, out _);

        GeneratorTestHelper.Reported(driver).Should().ContainSingle().Which.Should().StartWith(message);
        driver.GetRunResult().Diagnostics.Single().Severity.Should().Be(DiagnosticSeverity.Warning);
        // AddModule<AppModule>() must keep compiling, so that the rule is the only thing to fix.
        GeneratorTestHelper.HintNames(driver).Should().Contain("AppModule.g.cs");
    }

    [Theory]
    [InlineData("services.AddSingleton<IValidator<Place>>(new V(\"EGP\"));")]
    [InlineData("services.AddScoped<IValidator<Place>>(_ => new V(\"EGP\"));")]
    [InlineData("services.AddScoped<IValidator<Place>>(_ => { V made = new(\"EGP\"); return made; });")]
    [InlineData("var made = new V(\"EGP\"); services.AddSingleton<IValidator<Place>>(sp => { _ = sp; return made; });")]
    [InlineData("services.AddScoped<IValidator<Place>>(sp => { V made; made = new V(\"EGP\"); return made; });")]
    [InlineData("services.AddScoped<IValidator<Place>>(sp => { V made; made = new(\"EGP\"); return made; });")]
    [InlineData(
        "services.AddScoped<IValidator<Place>>(sp => { IValidator<Place>? made = null; if (sp is not null) made = new V(\"EGP\"); return made!; });"
    )]
    [InlineData(
        "services.AddScoped<IValidator<Place>>(sp => { IValidator<Place> made; made = new V(\"EGP\"); return made; });"
    )]
    [InlineData("ServiceCollectionServiceExtensions.AddScoped<IValidator<Place>>(services, _ => new V(\"EGP\"));")]
    [InlineData("services.AddRules<V>();")]
    public void should_not_report_a_validator_that_is_registered_by_hand(string registration)
    {
        var driver = _Run(
            "public sealed class V(string currency) : AbstractValidator<Place>;" + _Setup(registration),
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    /// <summary>What one mistake breaks may be more than one registration, and the message about it still comes once.</summary>
    [Theory]
    [InlineData(
        "public static class Feature { private sealed record Cancel : IRequest; internal sealed class V : AbstractValidator<Cancel>; internal sealed class H : IRequestHandler<Cancel> { public ValueTask<Result> HandleAsync(Cancel r, CancellationToken t) => default; } }",
        "HA005 H:"
    )]
    [InlineData(
        "public sealed record Cancel : IRequest; public sealed class V(string name) : AbstractValidator<Place>, IValidator<Cancel> { public ValidationResult Validate(Cancel r) => new(); public Task<ValidationResult> ValidateAsync(Cancel r, CancellationToken t) => null!; }",
        "HA019 V:"
    )]
    [InlineData("public sealed class V(IValidator<Place> inner) : AbstractValidator<Place>;", "HA019 V:")]
    [InlineData(
        "public sealed class V(IDomainEventHandler<Order> inner) : IDomainEventHandler<Order> { public ValueTask HandleAsync(EventContext<Order> c, CancellationToken t) => default; }",
        "HA008 V:"
    )]
    [InlineData(
        "public class Outer<T> { public sealed class V : AbstractValidator<Place>; } public sealed class V(System.Collections.Generic.List<Outer<Place>.V> all) : AbstractValidator<Place>;",
        "HA019 V:"
    )]
    public void should_report_one_mistake_once(string declaration, string start)
    {
        var driver = _Run(declaration, out _);

        GeneratorTestHelper.Reported(driver).Should().ContainSingle().Which.Should().StartWith(start);
    }

    [Fact]
    public void should_report_a_validator_that_the_project_registers_only_as_itself()
    {
        // A send asks for the contract, so that line does not make it run.
        var driver = _Run(
            "public sealed class V(string currency) : AbstractValidator<Place>;"
                + _Setup("services.AddScoped(_ => new V(\"EGP\"));"),
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().ContainSingle().Which.Should().StartWith("HA019 V:");
    }

    [Fact]
    public void should_not_report_a_validator_that_is_only_the_base_of_another()
    {
        var driver = _Run(
            "public class Base : AbstractValidator<Place> { protected Base() { } } public sealed class V : Base;",
            out _
        );

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver)
            .Should()
            .Equal("Singleton global::FluentValidation.IValidator<global::Shop.Place>, global::Shop.V");
    }

    [Theory]
    [InlineData("services.AddScoped<V>(_ => new V());")]
    [InlineData("services.AddScoped<V>(_ => { V made = new(); return made; });")]
    [InlineData("ServiceCollectionServiceExtensions.AddScoped<V>(services);")]
    [InlineData("ServiceCollectionServiceExtensions.AddScoped(services, _ => new V());")]
    public void should_register_a_validator_that_the_project_registers_only_as_itself(string registration)
    {
        // Without the contract nobody would run it. The object stays the one that the project makes.
        var driver = _Run("public sealed class V : AbstractValidator<Place>;" + _Setup(registration), out var errors);

        GeneratorTestHelper.Errors(errors).Should().BeEmpty();
        _Registered(driver).Should().ContainSingle();
        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
    }

    [Fact]
    public void should_leave_a_validator_to_the_project_that_makes_it_with_its_own_arguments()
    {
        // The module would add a second object that knows nothing of the argument.
        const string validator = "public sealed class V(bool isStrict = false) : AbstractValidator<Place>;";

        var made = _Run(validator + _Setup("services.AddSingleton<IValidator<Place>>(new V(true));"), out _);
        var named = _Run(validator + _Setup("services.AddScoped<IValidator<Place>, V>();"), out _);

        GeneratorTestHelper.HintNames(made).Should().Equal("AppModule.g.cs");
        _Registered(named).Should().ContainSingle();
    }

    [Fact]
    public void should_register_a_validator_whose_constructor_dependency_does_not_exist()
    {
        var driver = _Run("public sealed class V(IMissing missing) : AbstractValidator<Order>;", out _);

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        _Registered(driver).Should().Equal(_OrderScoped);
    }

    [Fact]
    public void should_skip_a_validator_of_a_cross_assembly_protected_internal_type()
    {
        var sharedCompilation = GeneratorTestHelper.CreateCompilation(
            "SharedContracts",
            [
                (
                    "Shared.cs",
                    """
                    using System.Threading;
                    using System.Threading.Tasks;
                    using FluentValidation;
                    using FluentValidation.Results;

                    namespace SharedContracts;

                    public abstract class BaseValidator : IValidator<BaseValidator.SecretOrder>
                    {
                        protected internal sealed record SecretOrder(int Id);

                        ValidationResult IValidator<SecretOrder>.Validate(SecretOrder instance) => new();
                        Task<ValidationResult> IValidator<SecretOrder>.ValidateAsync(
                            SecretOrder instance,
                            CancellationToken cancellation
                        ) => Task.FromResult(new ValidationResult());
                        ValidationResult IValidator.Validate(IValidationContext context) => new();
                        Task<ValidationResult> IValidator.ValidateAsync(
                            IValidationContext context,
                            CancellationToken cancellation
                        ) => Task.FromResult(new ValidationResult());
                        IValidatorDescriptor IValidator.CreateDescriptor() => null!;
                        bool IValidator.CanValidateInstancesOfType(System.Type type) => type == typeof(SecretOrder);
                    }
                    """
                ),
            ],
            module: ""
        );
        using var stream = new MemoryStream();
        sharedCompilation.Emit(stream, cancellationToken: AbortToken).Success.Should().BeTrue();
        var sharedReference = MetadataReference.CreateFromImage(stream.ToArray());

        var compilation = GeneratorTestHelper
            .CreateCompilation(
                "Orders.Api",
                [
                    (
                        "Orders.Api.cs",
                        """
                        using SharedContracts;

                        namespace Shop;

                        public sealed class SecretValidator : BaseValidator;
                        """
                    ),
                ]
            )
            .AddReferences(sharedReference);

        var driver = GeneratorTestHelper.Run(compilation, out var output);

        GeneratorTestHelper.Reported(driver).Should().BeEmpty();
        GeneratorTestHelper.Errors(output.GetDiagnostics(AbortToken)).Should().BeEmpty();
        GeneratorTestHelper.HintNames(driver).Should().Equal("AppModule.g.cs");
    }

    private static string _Setup(string registration) =>
        "public static class Setup { public static void Add(IServiceCollection services) { "
        + registration
        + " } public static void AddRules<T>(this IServiceCollection services) { } }";

    private static GeneratorDriver _Run(string declaration, out ImmutableArray<Diagnostic> compilation) =>
        GeneratorTestHelper.Run(
            $$"""
            using System.Threading;
            using System.Threading.Tasks;
            using FluentValidation;
            using FluentValidation.Results;
            using Headless.Domain;
            using Headless.Mediator;
            using Headless.Primitives;
            using Microsoft.Extensions.DependencyInjection;

            namespace Shop;

            public interface IClock;
            public sealed record Order(int Id);
            public sealed record Place(int Id) : IRequest;

            {{declaration}}
            """,
            out compilation
        );

    private static IEnumerable<string> _Registered(GeneratorDriver driver) =>
        _Registration
            .Matches(GeneratorTestHelper.Source(driver, "AppModule.Validators.g.cs"))
            .Select(match => $"{match.Groups["lifetime"].Value} {match.Groups["types"].Value}");

    [GeneratedRegex(
        @"ModuleServices\.AddRole<(?<types>.+)>\(services, global::Microsoft\.Extensions\.DependencyInjection\.ServiceLifetime\.(?<lifetime>\w+)\);",
        RegexOptions.ExplicitCapture,
        matchTimeoutMilliseconds: 1000
    )]
    private static partial Regex _Registration { get; }
}
