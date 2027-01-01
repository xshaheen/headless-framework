// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using System.Globalization;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;
using Tests.Helpers;

namespace Tests;

public sealed class ValidationTextAnalyzerTests : TestBase
{
    private const string _English =
        "{ \"errors\": { \"validation\": { \"name\": \"The name is too long.\" } }, \"text\": { \"hint\": \"Use a short name.\" } }";

    private const string _Arabic =
        "{ \"errors\": { \"name\": \"الاسم طويل جدا.\" }, \"text\": { \"hint\": \"استخدم اسما قصيرا.\" } }";

    private static readonly (string, string)[] _TwoLanguages =
    [
        ("/proj/Resources/Order.en.res.json", _English),
        ("/proj/Resources/Order.ar.res.json", _Arabic),
    ];

    [Theory]
    [InlineData("\"The name is too long.\"")]
    [InlineData("$\"The name has over {Max} characters.\"")]
    [InlineData("_ => \"The name is too long.\"")]
    [InlineData("(_, name) => $\"The name {name} is too long.\"")]
    [InlineData("_ => { return \"The name is too long.\"; }")]
    [InlineData("Text")]
    public async Task should_report_HRESX101_for_text_in_the_validator_of_a_request(string argument)
    {
        // when
        var diagnostics = await _AnalyzeAsync(_Command($".WithMessage({argument})"));

        // then
        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HRESX101");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Warning);
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("in this one language")
            .And.Contain("WithError(() => OrderErrors.Name())")
            .And.Contain("WithMessage(_ => OrderText.Name())");
        argument.Should().Contain(_TextAt(diagnostic));
    }

    [Theory]
    [InlineData(".WithError(() => OrderErrors.Name())")]
    [InlineData(".WithMessage(_ => OrderText.Hint())")]
    [InlineData(".WithMessage(_ => $\"{OrderText.Hint()} ({Max})\")")]
    [InlineData(".WithMessage(\"{PropertyName}: {PropertyValue}\")")]
    // The localizer of the host translates by the code.
    [InlineData(".WithErrorCode(\"orders:name\").WithMessage(\"The name is too long.\")")]
    [InlineData(".WithMessage(\"The name is too long.\").WithSeverity(Severity.Error).WithErrorCode(\"orders:name\")")]
    // The text inside the call is a separator of values.
    [InlineData(".WithMessage(x => string.Join(\", \", x.Name.Select(c => $\"SKU-{c}\")))")]
    [InlineData("")]
    public async Task should_accept_text_that_comes_from_the_catalog(string message)
    {
        (await _AnalyzeAsync(_Command(message))).Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_shared_rule_and_a_nested_validator_that_a_request_uses()
    {
        // given
        const string source = """
            public static class OrderRules
            {
                public static IRuleBuilderOptions<T, string> OrderName<T>(this IRuleBuilder<T, string> rule) =>
                    rule.ShortName();

                public static IRuleBuilderOptions<T, string> ShortName<T>(this IRuleBuilder<T, string> rule) =>
                    rule.MaximumLength(5).WithMessage("shared rule");
            }

            public sealed record Line(string Sku);

            public sealed class LineValidator : AbstractValidator<Line>
            {
                public LineValidator() => RuleFor(x => x.Sku).NotEmpty().WithMessage("nested validator");
            }

            public abstract class NamedValidator<T> : AbstractValidator<T>
            {
                protected void Named(Expression<Func<T, string>> name) => RuleFor(name).NotEmpty().WithMessage("base validator");
            }

            public sealed record CreateOrder(string Name, Line Line) : IRequest;

            public sealed class CreateOrderValidator : NamedValidator<CreateOrder>
            {
                public CreateOrderValidator()
                {
                    RuleFor(x => x.Name).OrderName();
                    RuleFor(x => x.Line).SetValidator(new LineValidator());
                }
            }
            """;

        // when
        var diagnostics = await _AnalyzeAsync(source);

        // then
        diagnostics
            .Select(_TextAt)
            .Should()
            .BeEquivalentTo("\"shared rule\"", "\"nested validator\"", "\"base validator\"");
    }

    [Fact]
    public async Task should_report_HRESX101_for_injected_child_validators_attached_via_set_validator_or_include()
    {
        // given
        const string source = """
            public record Line(string Sku);

            public sealed record SpecialLine(string Sku, string Note) : Line(Sku);

            public sealed record Tag(string Label);

            public sealed class LineValidator : AbstractValidator<Line>
            {
                public LineValidator() => RuleFor(x => x.Sku).NotEmpty().WithMessage("injected child validator");
            }

            public sealed class ExtraLineValidator : AbstractValidator<Line>
            {
                public ExtraLineValidator() => RuleFor(x => x.Sku).NotEmpty().WithMessage("factory child validator");
            }

            public sealed class SpecialLineValidator : AbstractValidator<SpecialLine>
            {
                public SpecialLineValidator() => RuleFor(x => x.Note).NotEmpty().WithMessage("polymorphic child validator");
            }

            public sealed class TagValidator : AbstractValidator<Tag>
            {
                public static readonly TagValidator Instance = new();

                public TagValidator() => RuleFor(x => x.Label).NotEmpty().WithMessage("singleton child validator");
            }

            public interface INamedOrder { string Name { get; } }

            public sealed record CreateOrder(string Name, Line Line, Line ExtraLine, Line PolymorphicLine, Tag[] Tags) : INamedOrder, IRequest;

            public sealed class SharedNameValidator : AbstractValidator<INamedOrder>
            {
                public SharedNameValidator() => RuleFor(x => x.Name).NotEmpty().WithMessage("included validator");
            }

            public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
            {
                public CreateOrderValidator(
                    LineValidator lineValidator,
                    ExtraLineValidator extraLineValidator,
                    SpecialLineValidator specialLineValidator,
                    SharedNameValidator sharedNameValidator
                )
                {
                    Include(sharedNameValidator);
                    RuleFor(x => x.Line).SetValidator(lineValidator);
                    RuleFor(x => x.ExtraLine).SetValidator(_ => extraLineValidator);
                    RuleFor(x => x.PolymorphicLine).SetInheritanceValidator(v => v.Add(specialLineValidator));
                    RuleForEach(x => x.Tags).SetValidator(TagValidator.Instance);
                }
            }

            public sealed class OrderOptions { public Line Line { get; set; } = new(""); }

            public sealed class OptionsLineValidator : AbstractValidator<Line>
            {
                public OptionsLineValidator() => RuleFor(x => x.Sku).NotEmpty().WithMessage("options child validator");
            }

            public sealed class OrderOptionsValidator : AbstractValidator<OrderOptions>
            {
                public OrderOptionsValidator(OptionsLineValidator optionsLineValidator) =>
                    RuleFor(x => x.Line).SetValidator(optionsLineValidator);
            }
            """;

        // when
        var diagnostics = await _AnalyzeAsync(source);

        // then
        diagnostics
            .Select(_TextAt)
            .Should()
            .BeEquivalentTo(
                "\"injected child validator\"",
                "\"factory child validator\"",
                "\"polymorphic child validator\"",
                "\"singleton child validator\"",
                "\"included validator\""
            );
    }

    [Fact]
    public async Task should_report_the_text_of_a_rule_whose_code_belongs_to_another_rule()
    {
        // given
        var source = _Command(
            ".WithErrorCode(\"orders:name\").NotEmpty().WithMessage(\"no code\").MinimumLength(2).WithErrorCode(\"orders:short\")"
        );

        // when
        var diagnostics = await _AnalyzeAsync(source);

        // then
        _TextAt(diagnostics.Should().ContainSingle().Subject).Should().Be("\"no code\"");
    }

    [Fact]
    public async Task should_report_a_shared_rule_that_returns_nothing()
    {
        // given
        const string source = """
            public static class OrderRules
            {
                public static void Name<T>(IRuleBuilder<T, string> rule) => Short(rule);

                private static void Short<T>(IRuleBuilder<T, string> rule) =>
                    rule.MaximumLength(5).WithMessage("shared rule");
            }

            public sealed record CreateOrder(string Name) : IRequest;

            public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
            {
                public CreateOrderValidator() => OrderRules.Name(RuleFor(x => x.Name));
            }
            """;

        // when
        var diagnostics = await _AnalyzeAsync(source);

        // then
        _TextAt(diagnostics.Should().ContainSingle().Subject).Should().Be("\"shared rule\"");
    }

    [Fact]
    public async Task should_accept_the_other_text_of_a_validator_that_lends_a_request_one_rule()
    {
        // The request runs the method alone, and the text of the rules around it is for the person who runs the host.
        const string source = """
            public sealed class OrderOptions { public string Url { get; set; } = ""; }

            public sealed class OrderOptionsValidator : AbstractValidator<OrderOptions>
            {
                public OrderOptionsValidator()
                {
                    RuleFor(x => x.Url).NotEmpty().WithMessage("Set Orders:Url.");
                    Scheme(RuleFor(x => x.Url)).WithMessage("Set a scheme in Orders:Url.");
                }

                public static IRuleBuilderOptions<T, string> Scheme<T>(IRuleBuilder<T, string> rule) =>
                    rule.Must(url => url.Contains(':'));
            }

            public sealed record CreateOrder(string Url) : IRequest;

            public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
            {
                public CreateOrderValidator() => OrderOptionsValidator.Scheme(RuleFor(x => x.Url));
            }
            """;

        (await _AnalyzeAsync(source)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_the_text_a_request_validator_only_inherits()
    {
        // Neither request validator has a member of its own, so only its declaration says that it runs these rules.
        const string source = """
            public abstract class NamedRequest { public string Name { get; init; } = ""; }

            public abstract class NamedValidator<T> : AbstractValidator<T>
                where T : NamedRequest
            {
                protected NamedValidator() => RuleFor(x => x.Name).NotEmpty().WithMessage("generic base");
            }

            public sealed class CreateOrder : NamedRequest, IRequest;

            public sealed class CreateOrderValidator : NamedValidator<CreateOrder>;

            public sealed class RenameOrder : NamedRequest, IRequest;

            public abstract class RenameValidator : AbstractValidator<RenameOrder>
            {
                protected RenameValidator() => RuleFor(x => x.Name).NotEmpty().WithMessage("plain base");
            }

            public sealed class RenameOrderValidator : RenameValidator;
            """;

        (await _AnalyzeAsync(source)).Select(_TextAt).Should().BeEquivalentTo("\"generic base\"", "\"plain base\"");
    }

    [Fact]
    public async Task should_accept_the_text_of_a_shared_validator_that_no_request_validator_inherits()
    {
        const string source = """
            public abstract class NamedOptions { public string Name { get; set; } = ""; }

            public abstract class NamedValidator<T> : AbstractValidator<T>
                where T : NamedOptions
            {
                protected NamedValidator() => RuleFor(x => x.Name).NotEmpty().WithMessage("Set Orders:Name.");
            }

            public sealed class OrderOptions : NamedOptions;

            public sealed class OrderOptionsValidator : NamedValidator<OrderOptions>;

            public sealed record CreateOrder(string Name) : IRequest;

            public sealed class CreateOrderValidator : AbstractValidator<CreateOrder>
            {
                public CreateOrderValidator() => RuleFor(x => x.Name).NotEmpty();
            }
            """;

        (await _AnalyzeAsync(source)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_text_that_only_a_validator_of_options_uses()
    {
        // The person who configures the host reads this text, and the file around it is not translated either.
        const string source = """
            public static class OptionsRules
            {
                public static IRuleBuilderOptions<T, string> HttpsUrl<T>(this IRuleBuilder<T, string> rule) =>
                    rule.Must(url => url.StartsWith("https")).WithMessage("The URL must be https.");
            }

            public sealed class OrderOptions { public string Url { get; set; } = ""; }

            public sealed class OrderOptionsValidator : AbstractValidator<OrderOptions>
            {
                public OrderOptionsValidator() => RuleFor(x => x.Url).HttpsUrl().NotEmpty().WithMessage("Set Orders:Url.");
            }
            """;

        (await _AnalyzeAsync(source)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_text_in_a_project_with_one_language()
    {
        // given
        var source = _Command(".WithMessage(\"The name is too long.\")");

        // when
        var none = await _AnalyzeAsync(source, []);
        var one = await _AnalyzeAsync(source, [_TwoLanguages[0]]);
        var twoCatalogs = await _AnalyzeAsync(
            source,
            [_TwoLanguages[0], ("/proj/Resources/Cart.en.res.json", _English)]
        );
        var skipped = await _AnalyzeAsync(
            source,
            _TwoLanguages,
            new(StringComparer.Ordinal)
            {
                [_TwoLanguages[1].Item1] = new(StringComparer.Ordinal)
                {
                    ["build_metadata.AdditionalFiles.SkipFile"] = "true",
                },
            }
        );

        // then
        none.Should().BeEmpty();
        one.Should().BeEmpty();
        twoCatalogs.Should().BeEmpty();
        skipped.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_HRESX101_for_concatenated_conditional_coalesced_and_switch_messages()
    {
        // given
        const string source = """
            public sealed record CreateOrder(string Name, bool IsVip, string? Note, int Kind) : IRequest<Headless.Primitives.Result<int>>
            {
                public sealed class Validator : AbstractValidator<CreateOrder>
                {
                    private const int Max = 5;

                    public Validator()
                    {
                        RuleFor(x => x.Name).NotEmpty().WithMessage((_, name) => "The name " + name + " is too long.");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.IsVip ? "VIP name is required." : "Name is required.");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.IsVip ? OrderText.Hint() : "Fallback name is required.");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.Note ?? "Default name error.");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.Kind switch { 1 => "Kind one error.", _ => OrderText.Hint() });
                        RuleFor(x => x.Name).NotEmpty().WithMessage((_, name) => $"The name {name}" + " is invalid.");
                        RuleFor(x => x.Name).NotEmpty().WithMessage((_, name) => ("Wrapped " + name));

                        // Localized or non-word expressions stay accepted.
                        RuleFor(x => x.Name).NotEmpty().WithMessage(_ => OrderText.Hint() + " (" + Max + ")");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.IsVip ? OrderText.Hint() : OrderText.Hint());
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.Note ?? OrderText.Hint());
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.Note ?? "");
                        RuleFor(x => x.Name).NotEmpty().WithMessage(x => x.Kind switch { 1 => OrderText.Hint(), _ => OrderText.Hint() });
                    }
                }
            }
            """;

        // when
        var diagnostics = await _AnalyzeAsync(source);

        // then
        diagnostics
            .Where(d => string.Equals(d.Id, "HRESX101", StringComparison.Ordinal))
            .Select(_TextAt)
            .Should()
            .BeEquivalentTo(
                "\"The name \" + name + \" is too long.\"",
                "\"VIP name is required.\"",
                "\"Fallback name is required.\"",
                "\"Default name error.\"",
                "\"Kind one error.\"",
                "$\"The name {name}\" + \" is invalid.\"",
                "\"Wrapped \" + name"
            );
    }

    [Fact]
    public async Task should_report_HRESX101_when_neutral_catalog_uses_per_file_neutral_culture_metadata()
    {
        // given
        var source = _Command(".WithMessage(\"The name is too long.\")");
        var customNeutralMetadata = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal)
        {
            ["/proj/Resources/Order.custom.res.json"] = new(StringComparer.Ordinal)
            {
                ["build_metadata.AdditionalFiles.NeutralCulture"] = "custom",
            },
        };

        // when
        var twoLanguages = await _AnalyzeAsync(
            source,
            [("/proj/Resources/Order.custom.res.json", _English), ("/proj/Resources/Order.ar.res.json", _Arabic)],
            customNeutralMetadata
        );
        var singleLanguage = await _AnalyzeAsync(
            source,
            [("/proj/Resources/Order.custom.res.json", _English)],
            customNeutralMetadata
        );
        var withoutMetadata = await _AnalyzeAsync(
            source,
            [("/proj/Resources/Order.custom.res.json", _English), ("/proj/Resources/Order.ar.res.json", _Arabic)]
        );

        // then
        twoLanguages.Should().ContainSingle(d => d.Id == "HRESX101");
        singleLanguage.Should().BeEmpty();
        withoutMetadata.Should().BeEmpty();
    }

    private static string _Command(string message) => $$"""
        public sealed record CreateOrder(string Name) : IRequest<Headless.Primitives.Result<int>>
        {
            public sealed class Validator : AbstractValidator<CreateOrder>
            {
                private const int Max = 5;
                private const string Text = "The name is too long.";

                public Validator() => RuleFor(x => x.Name).MaximumLength(Max){{message}};
            }
        }
        """;

    private static string _TextAt(Diagnostic diagnostic) =>
        diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);

    private Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(
        string source,
        (string, string)[]? catalogs = null,
        Dictionary<string, Dictionary<string, string>>? perFileMetadata = null
    ) =>
        ResourceGeneratorTestHarness.RunAnalyzerAsync(
            [
                (
                    "/proj/Orders.cs",
                    $$"""
                    using System;
                    using System.Linq;
                    using System.Linq.Expressions;
                    using FluentValidation;
                    using Headless.Mediator;
                    using Headless.Primitives;
                    using TestApp;

                    namespace TestApp;

                    {{source}}
                    """
                ),
            ],
            catalogs ?? _TwoLanguages,
            perFileMetadata,
            AbortToken
        );
}
