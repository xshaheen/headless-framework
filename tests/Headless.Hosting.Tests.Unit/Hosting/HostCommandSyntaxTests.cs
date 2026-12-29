// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Hosting;
using Headless.Testing.Tests;

namespace Tests.Hosting;

public sealed class HostCommandSyntaxTests : TestBase
{
    private static readonly HostCommandSyntax _Syntax = new("keys", "Usage: keys")
    {
        Subcommands = ["list", "retire"],
        RequiresSubcommand = true,
        Options =
        [
            new("name", "-n", "--name") { AllowsRepeat = true },
            new("scope", "--scope"),
            new("version", "--version")
            {
                Subcommands = ["retire"],
                Accepts = static value => value is "1" or "2",
                ValueDescription = "1 or 2",
            },
            new("force", "--force") { IsSwitch = true },
            HostCommandOption.Timeout,
        ],
    };

    [Fact]
    public void should_parse_the_subcommand_options_switches_and_timeout()
    {
        // when
        var parsed = _Syntax.TryParse(
            ["retire", "-n", "a", "--name", "b", "--version", "2", "--force", "--timeout", "30"],
            out var arguments,
            out var error
        );

        // then
        parsed.Should().BeTrue(error);
        arguments!.Subcommand.Should().Be("retire");
        arguments.ValuesOf("name").Should().Equal("a", "b");
        arguments.ValueOf("version").Should().Be("2");
        arguments.Has("force").Should().BeTrue();
        arguments.Has("scope").Should().BeFalse();
        arguments.ValueOf("scope").Should().BeNull();
        arguments.Timeout.Should().Be(TimeSpan.FromSeconds(30));
        arguments.IsHelp.Should().BeFalse();
        arguments.Syntax.Should().BeSameAs(_Syntax);
    }

    [Theory]
    [InlineData(new string[0], "A subcommand is required.")]
    [InlineData(new[] { "shred" }, "Unknown keys command 'shred'.")]
    [InlineData(new[] { "list", "--bogus" }, "Unknown keys list option '--bogus'.")]
    [InlineData(new[] { "list", "--version", "1" }, "Unknown keys list option '--version'.")]
    [InlineData(new[] { "list", "--scope", "a", "--scope", "b" }, "The keys option '--scope' is given more than once.")]
    [InlineData(new[] { "list", "--force", "--force" }, "The keys option '--force' is given more than once.")]
    [InlineData(new[] { "list", "--scope" }, "The keys option '--scope' needs a value.")]
    [InlineData(new[] { "list", "--scope", "--force" }, "The keys option '--scope' needs a value.")]
    [InlineData(new[] { "list", "--scope", "-h" }, "The keys option '--scope' needs a value.")]
    [InlineData(new[] { "retire", "--version", "3" }, "The keys option '--version' needs 1 or 2, not '3'.")]
    [InlineData(
        new[] { "list", "--timeout", "0" },
        "The keys option '--timeout' needs a whole number of seconds between 1 and 4294967, not '0'."
    )]
    [InlineData(
        new[] { "list", "--timeout", "4294968" },
        "The keys option '--timeout' needs a whole number of seconds between 1 and 4294967, not '4294968'."
    )]
    public void should_refuse_invalid_arguments(string[] args, string expected)
    {
        // when
        var parsed = _Syntax.TryParse(args, out var arguments, out var error);

        // then
        parsed.Should().BeFalse();
        arguments.Should().BeNull();
        error.Should().Be(expected);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("list --help")]
    public void should_accept_help_without_the_required_subcommand(string commandLine)
    {
        // when
        var parsed = _Syntax.TryParse(commandLine.Split(' '), out var arguments, out _);

        // then
        parsed.Should().BeTrue();
        arguments!.IsHelp.Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("two words")]
    [InlineData("--keys")]
    public void should_refuse_a_verb_that_could_never_be_typed(string verb)
    {
        // when
        var create = () => new HostCommandSyntax(verb, "Usage: x");

        // then
        create.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("name")]
    [InlineData("--help")]
    [InlineData("-h")]
    public void should_refuse_a_flag_that_could_never_be_parsed(string flag)
    {
        // when
        var create = () => new HostCommandOption("value", flag);

        // then
        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_accept_the_maximum_timeout_supported_by_cancellation_token_source()
    {
        // when
        var parsed = _Syntax.TryParse(["list", "--timeout", "4294967"], out var arguments, out var error);

        // then
        parsed.Should().BeTrue(error);
        arguments!.Timeout.Should().Be(TimeSpan.FromSeconds(4_294_967));

        using var cts = new CancellationTokenSource();
        var cancelAfter = () => cts.CancelAfter(arguments.Timeout!.Value);
        cancelAfter.Should().NotThrow();
    }

    [Fact]
    public void should_match_option_for_active_subcommand_when_two_subcommands_share_a_flag()
    {
        // given
        var syntax = new HostCommandSyntax("data", "Usage: data")
        {
            Subcommands = ["list", "export"],
            RequiresSubcommand = true,
            Options =
            [
                new("list-format", "--format") { Subcommands = ["list"] },
                new("export-format", "--format") { Subcommands = ["export"] },
            ],
        };

        // when
        var parsed = syntax.TryParse(["export", "--format", "json"], out var arguments, out var error);

        // then
        parsed.Should().BeTrue(error);
        arguments!.ValueOf("export-format").Should().Be("json");
        arguments.Has("list-format").Should().BeFalse();
    }

    [Fact]
    public void should_align_columns_right_align_one_and_keep_messages_and_details_on_their_own_lines()
    {
        // when
        var table = HostCommandTable.Format(
            [
                new(["Schema", "orders", "Ok", HostCommandTable.Duration(TimeSpan.FromMilliseconds(5))]),
                new(["Queue", "a", "Failed", "120ms"], "line one\nline two", ["host: x"]),
            ],
            rightAlignedColumn: 3
        );

        // then
        table
            .Should()
            .Be(
                "Schema  orders  Ok        5ms\n"
                    + "Queue   a       Failed  120ms  line one line two\n"
                    + "    host: x\n"
            );
    }
}
