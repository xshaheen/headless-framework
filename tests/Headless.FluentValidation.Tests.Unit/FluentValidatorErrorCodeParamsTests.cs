// Copyright (c) Mahmoud Shaheen. All rights reserved.

using FluentValidation;
using Headless.FluentValidation;
using Headless.Primitives;

namespace Tests;

// Clients generate types from the declared params, so each test compares them with what the real rule sends.
public sealed class FluentValidatorErrorCodeParamsTests
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ResourceCatalogParam>?> _DeclaredParams =
        typeof(FluentValidatorErrorCodes)
            .Assembly.GetCustomAttributes(typeof(ResourceCatalogAttribute), inherit: false)
            .Cast<ResourceCatalogAttribute>()
            .SelectMany(attribute => attribute.CreateCatalog().Entries)
            .Where(entry => string.Equals(entry.Group, nameof(FluentValidatorErrorCodes), StringComparison.Ordinal))
            .ToDictionary(entry => entry.Code, entry => entry.Params, StringComparer.Ordinal);

    private static readonly Dictionary<string, Action<InlineValidator<Model>>> _BrokenRules = new(
        StringComparer.Ordinal
    )
    {
        [FluentValidatorErrorCodes.InvalidEmail] = v => v.RuleFor(x => x.Text).EmailAddress(),
        [FluentValidatorErrorCodes.InvalidCreditCard] = v => v.RuleFor(x => x.Text).CreditCard(),
        [FluentValidatorErrorCodes.GreaterThanOrEqual] = v => v.RuleFor(x => x.Number).GreaterThanOrEqualTo(10),
        [FluentValidatorErrorCodes.GreaterThan] = v => v.RuleFor(x => x.Number).GreaterThan(x => x.Limit),
        [FluentValidatorErrorCodes.LessThanOrEqual] = v => v.RuleFor(x => x.Number).LessThanOrEqualTo(1),
        [FluentValidatorErrorCodes.LessThan] = v => v.RuleFor(x => x.Number).LessThan(1),
        [FluentValidatorErrorCodes.MinimumLength] = v => v.RuleFor(x => x.Text).MinimumLength(10),
        [FluentValidatorErrorCodes.MaximumLength] = v => v.RuleFor(x => x.Text).MaximumLength(1),
        [FluentValidatorErrorCodes.InvalidLength] = v => v.RuleFor(x => x.Text).Length(10, 20),
        [FluentValidatorErrorCodes.ExactLength] = v => v.RuleFor(x => x.Text).Length(10),
        [FluentValidatorErrorCodes.InclusiveBetween] = v => v.RuleFor(x => x.Number).InclusiveBetween(10, 20),
        [FluentValidatorErrorCodes.ExclusiveBetween] = v => v.RuleFor(x => x.Number).ExclusiveBetween(10, 20),
        [FluentValidatorErrorCodes.InvalidScalePrecision] = v => v.RuleFor(x => x.Amount).PrecisionScale(3, 1, false),
        [FluentValidatorErrorCodes.MustBeEmpty] = v => v.RuleFor(x => x.Text).Empty(),
        [FluentValidatorErrorCodes.MustBeNotEmpty] = v => v.RuleFor(x => x.Missing).NotEmpty(),
        [FluentValidatorErrorCodes.MustBeNull] = v => v.RuleFor(x => x.Text).Null(),
        [FluentValidatorErrorCodes.MustBeNotNull] = v => v.RuleFor(x => x.Missing).NotNull(),
        [FluentValidatorErrorCodes.MustEqual] = v => v.RuleFor(x => x.Text).Equal("other"),
        [FluentValidatorErrorCodes.MustNotEqual] = v => v.RuleFor(x => x.Number).NotEqual(5),
        [FluentValidatorErrorCodes.EnumOutOfRange] = v => v.RuleFor(x => x.Day).IsInEnum(),
        [FluentValidatorErrorCodes.InvalidPattern] = v => v.RuleFor(x => x.Text).Matches("^[0-9]+$"),
        [FluentValidatorErrorCodes.InvalidCondition] = v => v.RuleFor(x => x.Text).Must(_ => false),
    };

    public static TheoryData<string> Codes => [.. _BrokenRules.Keys];

    [Fact]
    public void should_cover_every_built_in_code()
    {
        _BrokenRules.Keys.Should().BeEquivalentTo(_DeclaredParams.Keys);
    }

    [Theory]
    [MemberData(nameof(Codes))]
    public void should_declare_exactly_the_params_a_built_in_rule_sends(string code)
    {
        var sent = _Validate(_BrokenRules[code], code);

        // A property rule outside a collection has no index, so that is the only declared param it leaves out.
        sent.Keys.Append("collectionIndex")
            .Should()
            .BeEquivalentTo(_DeclaredParams[code]!.Select(param => param.Name));
        _ShouldMatchDeclaredTypes(code, sent);
    }

    [Fact]
    public void should_declare_the_index_a_collection_rule_sends()
    {
        const string code = FluentValidatorErrorCodes.MinimumLength;
        var sent = _Validate(v => v.RuleForEach(x => x.Items).MinimumLength(10), code);

        sent.Should().Contain("collectionIndex", 0);
        _ShouldMatchDeclaredTypes(code, sent);
    }

    [Fact]
    public void should_declare_a_nullable_property_name_for_a_rule_on_the_whole_object()
    {
        const string code = FluentValidatorErrorCodes.InvalidCondition;
        var sent = _Validate(v => v.RuleFor(x => x).Must(_ => false), code);

        sent.Should().Contain("propertyName", null).And.Contain("propertyPath", "");
        _ShouldMatchDeclaredTypes(code, sent);
    }

    private static IReadOnlyDictionary<string, object?> _Validate(Action<InlineValidator<Model>> rule, string code)
    {
        var validator = new InlineValidator<Model>();
        rule(validator);

        var error = validator.Validate(new Model()).Errors.ToValidationErrors().Single().Value.Single();
        error.Code.Should().Be(code);

        return error.Params!;
    }

    private static void _ShouldMatchDeclaredTypes(string code, IReadOnlyDictionary<string, object?> sent)
    {
        foreach (var param in _DeclaredParams[code]!)
        {
            if (!sent.TryGetValue(param.Name, out var value) || value is null)
            {
                param.IsNullable.Should().BeTrue($"{code} can leave out {param.Name}");
                continue;
            }

            var matches = param.Type switch
            {
                ResourceCatalogParamType.String => value is string,
                ResourceCatalogParamType.Int => value is int,
                ResourceCatalogParamType.Any => true,
                _ => false,
            };

            matches.Should().BeTrue($"{code} declares {param.Name} as {param.Type} and sends {value.GetType()}");
        }
    }

    private sealed class Model
    {
        public string Text => "abc";

        public string? Missing => null;

        public int Number => 5;

        public int Limit => 10;

        public decimal Amount => 123.456m;

        public DayOfWeek Day => (DayOfWeek)99;

        public IReadOnlyList<string> Items => ["abc"];
    }
}
