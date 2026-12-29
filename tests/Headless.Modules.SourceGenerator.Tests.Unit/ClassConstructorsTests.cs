// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Modules.SourceGenerator.Registrations;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>
/// The generator reads the common constructor from its source, because the compiler's own symbols cost much more there. It
/// must say what those symbols say.
/// </summary>
public sealed class ClassConstructorsTests : TestBase
{
    private const string _Services = """
        #nullable enable
        using System.Collections.Generic;
        using Microsoft.Extensions.DependencyInjection;
        using Time = IClock;
        public interface IClock;
        public interface IStore<T>;
        public class Rates { public sealed class Row; }
        public struct Money;
        public class Outer { private interface IHidden; }

        """;

    [Theory]
    [InlineData("public sealed class Subject;")]
    [InlineData("public sealed class Subject();")]
    [InlineData("public sealed class Subject { static Subject() { } }")]
    [InlineData("internal class Subject(IClock clock, Rates.Row row) { public object All => (clock, row); }")]
    [InlineData("public class Subject<T>(IStore<T> store) { public object Store => store; }")]
    [InlineData(
        "public sealed class Subject(IStore<int> store, IClock clock = null!) { public object All => (store, clock); }"
    )]
    [InlineData("public sealed class Subject(IEnumerable<IStore<string[]>> stores) { public object All => stores; }")]
    [InlineData("public sealed partial class Subject(IClock clock) { public object Clock => clock; }")]
    [InlineData("public sealed class Subject(Time time) { public object Time => time; }")]
    public void should_read_the_common_constructor_from_its_source(string declaration)
    {
        var (constructors, type) = _Read(declaration);

        constructors.All.Should().ContainSingle().Which.Symbol.Should().BeNull();
        _ShouldAgree(constructors, type);
    }

    [Theory]
    [InlineData("public sealed class Subject { public Subject(IClock clock) { } }")]
    [InlineData(
        "public sealed class Subject(IClock clock) { public Subject() : this(null!) { } public object C => clock; }"
    )]
    [InlineData("public sealed class Subject { private Subject() { } }")]
    [InlineData("public abstract class Subject;")]
    [InlineData("public sealed record Subject(IClock Clock);")]
    [InlineData("public struct Subject(IClock clock) { public object Clock => clock; }")]
    [InlineData("public sealed class Subject(IClock? clock) { public object? Clock => clock; }")]
    [InlineData("public sealed class Subject(IStore<string?> store) { public object Store => store; }")]
    [InlineData(
        "public sealed class Subject([FromKeyedServices(\"a\")] IClock clock) { public object Clock => clock; }"
    )]
    [InlineData("public sealed class Subject(string name, int count = 1) { public object All => (name, count); }")]
    [InlineData("public sealed class Subject(Money price) { public object Price => price; }")]
    [InlineData("public sealed class Subject(IClock[] clocks) { public object All => clocks; }")]
    [InlineData("public sealed class Subject<T>(T value) where T : class { public object Value => value; }")]
    [InlineData("public sealed class Subject(IMissing missing) { public object Missing => missing; }")]
    [InlineData("public sealed class Subject(IStore<Missing> store) { public object Store => store; }")]
    [InlineData("public sealed class Subject(IStore store) { public object Store => store; }")]
    [InlineData("public sealed class Subject(IStore<int, int> store) { public object Store => store; }")]
    [InlineData("public sealed class Subject(IStore<IStore> store) { public object Store => store; }")]
    [InlineData("public sealed class Subject(Outer.IHidden hidden) { public object Hidden => hidden; }")]
    [InlineData("public sealed class Subject(IStore<Outer.IHidden> store) { public object Store => store; }")]
    [InlineData(
        "public sealed partial class Subject(IClock clock); partial class Subject { public object C => clock; }"
    )]
    public void should_leave_every_other_constructor_to_the_compiler(string declaration)
    {
        var (constructors, type) = _Read(declaration);

        constructors.All.Should().NotBeEmpty().And.OnlyContain(constructor => constructor.Symbol != null);
        _ShouldAgree(constructors, type);
    }

    private (ClassConstructors Constructors, INamedTypeSymbol Type) _Read(string declaration)
    {
        var compilation = GeneratorTestHelper.CreateCompilation("Shop", [("Shop.cs", _Services + declaration)]);
        var type = compilation
            .GetSymbolsWithName("Subject", SymbolFilter.Type, AbortToken)
            .Cast<INamedTypeSymbol>()
            .Single();

        return (new ClassConstructors(type, compilation, AbortToken), type);
    }

    private static void _ShouldAgree(ClassConstructors read, INamedTypeSymbol type) =>
        read
            .All.Select(constructor =>
                (constructor.IsPublic, Parameters: string.Join(", ", constructor.Parameters.Select(_Describe)))
            )
            .Should()
            .Equal(
                type.InstanceConstructors.Select(constructor =>
                    (
                        constructor.DeclaredAccessibility is Accessibility.Public,
                        string.Join(", ", constructor.Parameters.Select(x => _Describe(new ConstructorParameter(x))))
                    )
                )
            );

    private static string _Describe(ConstructorParameter parameter) =>
        $"{parameter.Type.ToDisplayString()} {parameter.HasDefaultValue} {parameter.IsKeyed}";
}
