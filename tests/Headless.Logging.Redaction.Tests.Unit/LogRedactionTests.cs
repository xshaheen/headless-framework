// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Headless.Hosting;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Buffering;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Tests;

public sealed partial class LogRedactionTests : TestBase
{
    private const string _HostingCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    [Fact]
    public void should_redact_a_classified_logger_message_parameter_in_text_and_properties()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services => services.AddHeadlessRedaction());
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, "alice@example.com", 42);

        // then: the parameter is present with the redactor's output, the text is filled, and the raw value is nowhere
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("User  placed order 42");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", string.Empty));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("OrderId", 42));
        entry.Properties.Select(p => p.Value?.ToString()).Should().NotContain("alice@example.com");
    }

    [Fact]
    public void should_return_one_redacting_logger_per_category()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services => services.AddHeadlessRedaction());
        var factory = provider.GetRequiredService<ILoggerFactory>();

        // when
        var first = factory.CreateLogger("App");
        var second = factory.CreateLogger("App");
        var other = factory.CreateLogger("Other");
        LogOrderPlaced(second, "alice@example.com", 42);

        // then
        second.Should().BeSameAs(first);
        other.Should().NotBeSameAs(first);
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("User  placed order 42");
    }

    [Fact]
    public void should_pseudonymize_a_classified_parameter_when_the_redactor_does()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
            services.AddHeadlessRedaction(setup =>
                setup.ConfigureRedaction(redaction =>
                    redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
                )
            )
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, "alice@example.com", 42);

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("User ***** placed order 42");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", "*****"));
    }

    [Fact]
    public void should_keep_a_null_classified_parameter_null()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services => services.AddHeadlessRedaction());
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, email: null, 7);

        // then
        sink.Entries.Should()
            .ContainSingle()
            .Which.Properties.Should()
            .Contain(new KeyValuePair<string, object?>("Email", null));
    }

    [Fact]
    public void should_pass_entries_through_untouched_when_no_redactor_is_registered()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, _ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        logger.LogInformation("Plain {Value}", 1);

        // then
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("Plain 1");
    }

    [Fact]
    public void should_rewrite_a_declared_credential_path_in_the_hosting_scope_and_request_lines()
    {
        // given: the hosting layer names the path RequestPath in its scope and Path in its request lines
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
            services.AddSingleton<ILogPathRedactor>(new PrefixPathRedactor("/files"))
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when
        using (logger.BeginScope(new LogValues(("RequestPath", "/files/secret-token"), ("RequestId", "0HN"))))
        {
            logger.Log(
                LogLevel.Information,
                default,
                new LogValues(("Path", "/files/secret-token")),
                exception: null,
                (_, _) => "Request starting /files/secret-token"
            );
        }

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request starting /files/***");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Path", "/files/***"));
        sink.Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(new KeyValuePair<string, object?>("RequestPath", "/files/***"))
            .And.Contain(new KeyValuePair<string, object?>("RequestId", "0HN"));
    }

    [Fact]
    public void should_replace_each_query_value_in_the_request_lines_and_keep_the_names()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static _ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when
        logger.Log(
            LogLevel.Information,
            default,
            new LogValues(("Path", "/search"), ("QueryString", "?email=jane@x.test&page=2&flag")),
            exception: null,
            (_, _) => "Request starting GET http://localhost/search?email=jane@x.test&page=2&flag - -"
        );

        // then: a parameter with no value is replaced whole, since a token can be passed bare
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry
            .Text.Should()
            .Be("Request starting GET http://localhost/search?email=Redacted&page=Redacted&Redacted - -");
        entry
            .Properties.Should()
            .Contain(new KeyValuePair<string, object?>("QueryString", "?email=Redacted&page=Redacted&Redacted"))
            .And.Contain(new KeyValuePair<string, object?>("Path", "/search"));
    }

    [Fact]
    public void should_leave_an_empty_query_untouched()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static _ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);
        var values = new LogValues(("Path", "/search"), ("QueryString", string.Empty));

        // when
        logger.Log(LogLevel.Information, default, values, exception: null, (_, _) => "Request starting /search");

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request starting /search");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("QueryString", string.Empty));
    }

    [Fact]
    public void should_replace_a_bare_query_parameter_whole()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static _ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);
        var values = new LogValues(("Path", "/search"), ("QueryString", "?sk_live_abc123"));

        // when
        logger.Log(LogLevel.Information, default, values, exception: null, (_, _) =>
            "Request starting /search?sk_live_abc123"
        );

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request starting /search?Redacted");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("QueryString", "?Redacted"));
    }

    [Fact]
    public void should_redact_both_a_declared_credential_path_and_the_query_in_one_request_line()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
            services.AddSingleton<ILogPathRedactor>(new PrefixPathRedactor("/files"))
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when
        logger.Log(
            LogLevel.Information,
            default,
            new LogValues(("Path", "/files/secret-token"), ("QueryString", "?sig=abc")),
            exception: null,
            (_, _) => "Request finished GET /files/secret-token?sig=abc - 200"
        );

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request finished GET /files/***?sig=Redacted - 200");
        entry
            .Properties.Should()
            .Contain(new KeyValuePair<string, object?>("Path", "/files/***"))
            .And.Contain(new KeyValuePair<string, object?>("QueryString", "?sig=Redacted"));
    }

    [Fact]
    public void should_redact_every_query_value_when_one_of_them_holds_the_credential_path()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
            services.AddSingleton<ILogPathRedactor>(new PrefixPathRedactor("/files"))
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when: the query repeats the path, so a path replacement made first would hide the query from its own
        logger.Log(
            LogLevel.Information,
            default,
            new LogValues(
                ("Path", "/files/secret-token"),
                ("QueryString", "?next=/files/secret-token&email=jane@x.test")
            ),
            exception: null,
            (_, _) => "Request starting GET /files/secret-token?next=/files/secret-token&email=jane@x.test"
        );

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request starting GET /files/***?next=Redacted&email=Redacted");
        entry.Text.Should().NotContain("jane@x.test").And.NotContain("secret-token");
        entry
            .Properties.Should()
            .Contain(new KeyValuePair<string, object?>("Path", "/files/***"))
            .And.Contain(new KeyValuePair<string, object?>("QueryString", "?next=Redacted&email=Redacted"));
    }

    [Fact]
    public void should_leave_other_categories_and_other_paths_untouched()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
            services.AddSingleton<ILogPathRedactor>(new PrefixPathRedactor("/files"))
        );
        var factory = provider.GetRequiredService<ILoggerFactory>();

        // when
        factory
            .CreateLogger(_HostingCategory)
            .Log(LogLevel.Information, default, new LogValues(("Path", "/orders/7")), null, (_, _) => "line");
        factory
            .CreateLogger("App")
            .Log(LogLevel.Information, default, new LogValues(("Path", "/files/token")), null, (_, _) => "app");

        // then
        sink.Entries.Select(e => e.Properties.Single().Value).Should().Equal("/orders/7", "/files/token");
    }

    [Fact]
    public void should_wrap_the_factory_once_when_registered_twice()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
        {
            services.AddHeadlessRedaction();
            services.AddHeadlessRedaction();
        });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, "alice@example.com", 1);

        // then: a double wrap would redact an already-copied state and still pass; the factory chain must stay one deep
        provider.GetRequiredService<ILoggerFactory>().GetType().Name.Should().Be("RedactingLoggerFactory");
        sink.Entries.Should().ContainSingle();
    }

    [Fact]
    public void should_wrap_the_later_factory_when_redaction_is_registered_again()
    {
        // given: another logger factory registered after AddHeadlessRedaction, then AddHeadlessRedaction again
        using var sink = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessRedaction();
        services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([sink]));
        services.AddHeadlessRedaction();
        using var provider = services.BuildServiceProvider();

        // when
        LogOrderPlaced(provider.GetRequiredService<ILoggerFactory>().CreateLogger("App"), "alice@example.com", 3);

        // then: the redacting factory is the one resolved, and it writes through the later factory's provider
        provider.GetRequiredService<ILoggerFactory>().GetType().Name.Should().Be("RedactingLoggerFactory");
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().NotContain("alice@example.com");
    }

    [Fact]
    public async Task should_warn_at_startup_when_a_later_logger_factory_replaces_the_redacting_one()
    {
        // given: another logger factory is registered after AddHeadlessRedaction
        using var sink = new CapturingProvider();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHeadlessRedaction();
        services.AddSingleton<ILoggerFactory>(_ => new LoggerFactory([sink]));
        await using var provider = services.BuildServiceProvider();

        // when
        await _RunStartupValidatorsAsync(provider);

        // then
        sink.Entries.Should()
            .ContainSingle(e => e.EventName == "LogRedactionFactoryReplaced")
            .Which.Text.Should()
            .Contain("Call AddHeadlessRedaction again after that logger factory registration");
    }

    [Fact]
    public async Task should_not_warn_when_the_factory_is_wrapped_or_nothing_is_redacted()
    {
        // given
        using var wrappedSink = new CapturingProvider();
        await using var wrapped = _Build(wrappedSink, services => services.AddHeadlessRedaction());
        using var bareSink = new CapturingProvider();
        await using var bare = _Build(bareSink, _ => { });

        // when
        await _RunStartupValidatorsAsync(wrapped);
        await _RunStartupValidatorsAsync(bare);

        // then
        wrappedSink.Entries.Should().BeEmpty();
        bareSink.Entries.Should().BeEmpty();
    }

    [LoggerMessage(1, LogLevel.Information, "User {Email} placed order {OrderId}")]
    private static partial void LogOrderPlaced(ILogger logger, [PrivateData] string? email, int orderId);

    [Fact]
    public void should_redact_a_property_classified_by_name_in_text_and_properties()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: a plain hole, where no attribute can reach the value
#pragma warning disable CA1848, CA1873, CA1727 // The extension-method call is the one no attribute reaches, and the lowercase hole checks that names match ignoring case.
        logger.LogInformation("Order {OrderId} placed by {email}", 42, "alice@example.com");
#pragma warning restore CA1848, CA1873, CA1727

        // then: the name matches ignoring case, and the other values keep their type
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Order 42 placed by *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("email", "*****"));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("OrderId", 42));
    }

    [Fact]
    public void should_give_a_name_classified_value_the_same_pseudonym_as_an_attribute_classified_one()
    {
        // given: an HMAC key, so both paths pseudonymize
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services =>
            services.AddHeadlessRedaction(static setup =>
                setup
                    .UseHmac(static hmac =>
                    {
                        hmac.Key = Convert.ToBase64String(new byte[32]);
                        hmac.KeyId = 1;
                    })
                    .ClassifyProperty("Email", HeadlessDataClassifications.Private)
            )
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, "alice@example.com", 42);
#pragma warning disable CA1848, CA1873 // The test logs through the extension method on purpose: it is the call no attribute reaches.
        logger.LogInformation("Signed in as {Email}", "alice@example.com");
#pragma warning restore CA1848, CA1873

        // then: operators can still tell both events concern the same person
        var attributed = sink.Entries[0]
            .Properties.Single(p => string.Equals(p.Key, "Email", StringComparison.Ordinal))
            .Value;
        var named = sink.Entries[1]
            .Properties.Single(p => string.Equals(p.Key, "Email", StringComparison.Ordinal))
            .Value;
        attributed.Should().NotBe("alice@example.com");
        named.Should().Be(attributed);
    }

    [Fact]
    public void should_redact_a_name_classified_scope_value_and_collection_elements()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        using (
            logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["Email"] = "alice@example.com" }
            )
        )
        {
#pragma warning disable CA1848, CA1873 // The test logs through the extension method on purpose: it is the call no attribute reaches.
            logger.LogInformation("Notify {Email}", new List<string?> { "alice@example.com", null, "bob@example.com" });
#pragma warning restore CA1848, CA1873
        }

        // then: each element is redacted on its own, so the count and the nulls stay
        sink.Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(new KeyValuePair<string, object?>("Email", "*****"));
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Notify *****, (null), *****");
        entry
            .Properties.Single(p => string.Equals(p.Key, "Email", StringComparison.Ordinal))
            .Value.Should()
            .BeEquivalentTo(new[] { "*****", "(null)", "*****" });
    }

    [Fact]
    public void should_redact_a_name_classified_buffer_as_one_value()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Token")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
#pragma warning disable CA1848, CA1873 // The test logs through the extension method on purpose: it is the call no attribute reaches.
        logger.LogInformation("Key {Token}", new byte[] { 1, 2, 3 });
#pragma warning restore CA1848, CA1873

        // then: one token for the whole buffer, not one per byte
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Key *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Token", "*****"));
    }

    [Fact]
    public void should_redact_a_name_classified_plain_parameter_beside_an_attribute_classified_one()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services =>
            services.AddHeadlessRedaction(static setup =>
                setup
                    .ConfigureRedaction(static redaction =>
                        redaction.SetRedactor<StarRedactor>(
                            new DataClassificationSet(HeadlessDataClassifications.Private)
                        )
                    )
                    .ClassifyProperty("OrderId", HeadlessDataClassifications.Private)
            )
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(logger, "alice@example.com", 420042);

        // then: one entry is never half redacted
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("User ***** placed order *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("OrderId", "*****"));
    }

    [Fact]
    public void should_throw_when_a_classified_property_name_is_empty()
    {
        var services = new ServiceCollection();

        var empty = () =>
            services.AddHeadlessRedaction(static setup =>
                setup.ClassifyProperty(string.Empty, HeadlessDataClassifications.Private)
            );

        empty.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void should_project_an_object_passed_as_the_scope_itself()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: the record is the scope, not a value inside a key/value scope
        using (logger.BeginScope(new Customer("alice@example.com", "gold")))
        {
#pragma warning disable CA1848 // The test logs through the extension method on purpose: it is the call no attribute reaches.
            logger.LogInformation("Inside");
#pragma warning restore CA1848
        }

        // then: the provider receives the redacted text, never the record that prints the raw member
        var scope = sink.ScopeObjects.Should().ContainSingle().Which.Should().BeOfType<string>().Subject;
        scope.Should().Contain("*****").And.NotContain("alice@example.com");
    }

    [Theory]
    [InlineData("Sent to {@Email}", "@Email")]
    [InlineData("Sent to {$Email}", "$Email")]
    public void should_redact_a_classified_name_written_with_a_capture_sigil(string template, string key)
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
#pragma warning disable CA1848, CA1873, CA2254 // The template varies by case on purpose, through the call no attribute reaches.
        logger.LogInformation(template, "alice@example.com");
#pragma warning restore CA1848, CA1873, CA2254

        // then: the name matches without the sigil, and the emitted key keeps it
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Sent to *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>(key, "*****"));
        entry.Properties.Select(p => p.Value?.ToString()).Should().NotContain("alice@example.com");
    }

    [Fact]
    public void should_redact_a_classified_value_whose_hole_has_a_format()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Birthday")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: the format renders the raw value differently from its plain text form
#pragma warning disable CA1848, CA1873 // The test logs through the extension method on purpose: it is the call no attribute reaches.
        logger.LogInformation("Born {Birthday:yyyy-MM-dd}", new DateTime(1990, 1, 2, 0, 0, 0, DateTimeKind.Utc));
#pragma warning restore CA1848, CA1873

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Born *****").And.NotContain("1990-01-02");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Birthday", "*****"));
    }

    [Fact]
    public void should_keep_literal_text_that_contains_a_short_classified_value()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Age")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: the raw value "17" also occurs inside the template's literal "2017"
#pragma warning disable CA1848, CA1873 // The test logs through the extension method on purpose: it is the call no attribute reaches.
        logger.LogInformation("Member since 2017, age {Age}", 17);
#pragma warning restore CA1848, CA1873

        // then: only the hole is redacted
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be("Member since 2017, age *****");
    }

    [Fact]
    public void should_fall_back_when_the_values_do_not_match_a_template_already_rendered()
    {
        // given: the template has been rendered once from matching values
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Age")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        logger.LogInformation("Member since 2017, age {Age}", "17");

        // when: a custom state carries the same template, but names its classified value differently from the hole
        logger.Log(
            LogLevel.Information,
            default,
            new LogValues(("@Age", "17"), ("{OriginalFormat}", "Member since 2017, age {Age}")),
            exception: null,
            (_, _) => "Member since 2017, age 17"
        );

        // then: the second entry is rewritten rather than rendered from a template its values do not match
        sink.Entries.Select(e => e.Text)
            .Should()
            .Equal("Member since 2017, age *****", "Member since 20*****, age *****");
    }

    [Fact]
    public void should_render_from_the_template_when_more_templates_were_logged_than_are_kept()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Age")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: an app that builds its templates by interpolation makes a new one per call
        for (var i = 0; i < 1100; i++)
        {
#pragma warning disable CA2254 // The varying template is the case under test.
            logger.LogInformation($"Batch {i} since 2017, age {{Age}}", "17");
#pragma warning restore CA2254
        }

        // then: every entry, the last ones included, keeps its literal text and masks only the hole
        sink.Entries.Should().HaveCount(1100);
        sink.Entries[^1].Text.Should().Be("Batch 1099 since 2017, age *****");
        sink.Entries.Should().OnlyContain(e => e.Text.EndsWith(" since 2017, age *****", StringComparison.Ordinal));
    }

    [Fact]
    public void should_mask_every_occurrence_of_a_short_classified_value_when_the_state_has_no_template()
    {
        // given: a custom state carries no {OriginalFormat}, so the hole's position in the text is unknown
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("Age")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        logger.Log(LogLevel.Information, default, new LogValues(("Age", "17")), exception: null, (_, _) =>
            "Member since 2017, age 17"
        );

        // then: the text loses readability rather than risk the raw value surviving
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Member since 20*****, age *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Age", "*****"));
    }

    [Fact]
    public void should_render_a_generated_message_from_the_name_classified_values()
    {
        // given: a generated message with no classified parameter, so only the names classify its values
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services =>
            services.AddHeadlessRedaction(static setup =>
            {
                _StarPrivate("Birthday")(setup);
                setup.ClassifyProperty("Age", HeadlessDataClassifications.Private);
            })
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogMemberBorn(logger, new DateTime(1990, 1, 2, 0, 0, 0, DateTimeKind.Utc), 17);

        // then: the hole's format no longer hides the raw value, and the literal "2017" stays
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Born *****, member since 2017, age *****");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Age", "*****"));
    }

    [LoggerMessage(2, LogLevel.Information, "Born {Birthday:yyyy-MM-dd}, member since 2017, age {Age}")]
    private static partial void LogMemberBorn(ILogger logger, DateTime birthday, int age);

    public sealed record Customer([property: PrivateData] string Email, string Tier);

    private static Action<HeadlessRedactionSetupBuilder> _StarPrivate(string name) =>
        setup =>
            setup
                .ConfigureRedaction(static redaction =>
                    redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
                )
                .ClassifyProperty(name, HeadlessDataClassifications.Private);

    private static void _StarPrivateEmail(HeadlessRedactionSetupBuilder setup) =>
        setup
            .ConfigureRedaction(static redaction =>
                redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
            )
            .ClassifyProperty("Email", HeadlessDataClassifications.Private);

    [Fact]
    public void should_drop_disabled_levels_without_forwarding_or_redacting_when_no_log_buffer_is_registered()
    {
        // given: an inner logger that reports Debug as disabled and no LogBuffer registered
        using var sink = new DisabledLevelProvider(disabledLevel: LogLevel.Debug);
        var pathCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(sink);
        services.AddSingleton<ILogPathRedactor>(new CountingPathRedactor("/files", () => pathCalls++));
        services.AddHeadlessRedaction(static setup =>
            setup.ClassifyProperty("Email", HeadlessDataClassifications.Private).MaskText(@"\b\d{14}\b")
        );
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);
        var formatterCalls = 0;

        // when
        logger.Log(
            LogLevel.Debug,
            default,
            new LogValues(("Email", "alice@example.com"), ("Path", "/files/secret"), ("QueryString", "?token=abc")),
            exception: null,
            (_, _) =>
            {
                formatterCalls++;
                return "disabled line";
            }
        );

        // then: nothing is forwarded, redacted, or formatted
        sink.ReceivedCount.Should().Be(0);
        pathCalls.Should().Be(0);
        formatterCalls.Should().Be(0);
    }

    [Fact]
    public void should_redact_and_forward_disabled_levels_when_a_log_buffer_is_registered()
    {
        // given: an inner logger that reports Debug as disabled, with a LogBuffer service registered
        using var sink = new DisabledLevelProvider(disabledLevel: LogLevel.Debug);
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(sink);
        services.AddSingleton<LogBuffer, StubLogBuffer>();
        services.AddSingleton<ILogPathRedactor>(new PrefixPathRedactor("/files"));
        services.AddHeadlessRedaction(static setup =>
            setup.ClassifyProperty("Email", HeadlessDataClassifications.Private).MaskText(@"\b\d{14}\b")
        );
        using var provider = services.BuildServiceProvider();
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when
        logger.Log(
            LogLevel.Debug,
            default,
            new LogValues(("Email", "alice@example.com"), ("Path", "/files/secret"), ("QueryString", "?token=abc")),
            exception: null,
            static (_, _) => "Request starting /files/secret?token=abc for 29001011234567"
        );

        // then: the entry is forwarded, and every redaction stage ran before handing it on
        sink.ReceivedCount.Should().Be(1);
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be("Request starting /files/***?token=Redacted for ***");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", string.Empty));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Path", "/files/***"));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("QueryString", "?token=Redacted"));
    }

    private sealed class StubLogBuffer : LogBuffer
    {
        public override void Flush() { }

        public override bool TryEnqueue<TState>(IBufferedLogger bufferedLogger, in LogEntry<TState> logEntry) => false;
    }

    [Fact]
    public void should_pass_common_non_typecode_scalars_through_without_projection()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, _ => { });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var id = Guid.NewGuid();
        var when = new DateTimeOffset(2026, 6, 15, 10, 30, 0, TimeSpan.Zero);
        var duration = TimeSpan.FromSeconds(5);
        var date = new DateOnly(2026, 6, 15);
        var time = new TimeOnly(10, 30);

        // when
        logger.Log(
            LogLevel.Information,
            default,
            new LogValues(("Id", id), ("When", when), ("Duration", duration), ("Date", date), ("Time", time)),
            exception: null,
            (_, _) => "scalars"
        );

        // then: every value reaches the provider with its original CLR type intact
        var props = sink.Entries.Should().ContainSingle().Subject.Properties;
        props.Should().Contain(new KeyValuePair<string, object?>("Id", id));
        props.Should().Contain(new KeyValuePair<string, object?>("When", when));
        props.Should().Contain(new KeyValuePair<string, object?>("Duration", duration));
        props.Should().Contain(new KeyValuePair<string, object?>("Date", date));
        props.Should().Contain(new KeyValuePair<string, object?>("Time", time));
    }

    [Fact]
    public void should_keep_the_rest_of_the_message_readable_when_an_unclassified_hole_throws_beside_a_classified_name()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivate("B")));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: an unclassified hole throws in ToString or during enumeration beside a classified property
#pragma warning disable CA1848, CA1873 // Exercise template rendering when an unclassified hole throws.
        logger.LogInformation("Value {A} and {B}", new ThrowingValue(), "alice@example.com");
        logger.LogInformation("Value {A} and {B}", new ThrowingCollection(), "alice@example.com");
#pragma warning restore CA1848, CA1873

        // then: only the throwing hole becomes its placeholder and the rest of the line stays readable
        sink.Entries.Should().HaveCount(2);
        sink.Entries[0]
            .Text.Should()
            .Be($"Value {typeof(ThrowingValue)} (redaction failed: InvalidOperationException) and *****");
        sink.Entries[1]
            .Text.Should()
            .Be($"Value {typeof(ThrowingCollection)} (redaction failed: InvalidOperationException) and *****");
    }

    [Fact]
    public void should_contain_a_throwing_path_redactor_in_scope_request_lines_and_redact_any()
    {
        // given: a throwing path redactor followed by another that must not run once the first throws
        var secondCalls = 0;
        ILogPathRedactor[] redactors =
        [
            new ThrowingPathRedactor(),
            new CountingPathRedactor("/files", () => secondCalls++),
        ];
        const string expected = "System.String (redaction failed: InvalidOperationException)";

        // when / then: direct helper call contains the failure and stops asking later redactors
        ILogPathRedactor.RedactAny(redactors, "/files/secret").Should().Be(expected);
        secondCalls.Should().Be(0);

        // given: the same pair registered in a host logger
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, services =>
        {
            services.AddSingleton<ILogPathRedactor>(new ThrowingPathRedactor());
            services.AddSingleton<ILogPathRedactor>(new CountingPathRedactor("/files", () => secondCalls++));
        });
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger(_HostingCategory);

        // when: hosting scope and request line run with the throwing path redactor
        using (logger.BeginScope(new LogValues(("RequestPath", "/files/secret-token"))))
        {
            logger.Log(
                LogLevel.Information,
                default,
                new LogValues(("Path", "/files/secret-token")),
                exception: null,
                (_, _) => "Request starting /files/secret-token"
            );
        }

        // then: neither call fails, later redactors are not asked, and the raw path never reaches the sink
        secondCalls.Should().Be(0);
        sink.Scopes.Should()
            .ContainSingle()
            .Which.Should()
            .Contain(new KeyValuePair<string, object?>("RequestPath", expected));
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Text.Should().Be($"Request starting {expected}");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Path", expected));
    }

    [Fact]
    public void should_contain_throwing_value_redactor_and_provider_for_classified_logger_message_parameters()
    {
        // given: (1) throwing value ToString
        using var valueSink = new CapturingProvider();
        using var valueProvider = _Build(valueSink, static services =>
            services.AddHeadlessRedaction(static setup =>
                setup.ConfigureRedaction(static redaction =>
                    redaction.SetRedactor<StarRedactor>(new DataClassificationSet(HeadlessDataClassifications.Private))
                )
            )
        );
        var valueLogger = valueProvider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogClassifiedObject(valueLogger, new ThrowingValue());

        // then
        var valuePlaceholder = $"{typeof(ThrowingValue)} (redaction failed: InvalidOperationException)";
        var valueEntry = valueSink.Entries.Should().ContainSingle().Subject;
        valueEntry.Text.Should().Be($"Classified {valuePlaceholder}");
        valueEntry.Properties.Should().Contain(new KeyValuePair<string, object?>("Value", valuePlaceholder));

        // given: (2) throwing Redactor
        using var redactorSink = new CapturingProvider();
        using var redactorProvider = _Build(redactorSink, static services =>
            services.AddHeadlessRedaction(static setup =>
                setup.ConfigureRedaction(static redaction =>
                    redaction.SetRedactor<ThrowingRedactor>(
                        new DataClassificationSet(HeadlessDataClassifications.Private)
                    )
                )
            )
        );
        var redactorLogger = redactorProvider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(redactorLogger, "alice@example.com", 42);

        // then
        const string stringPlaceholder = "System.String (redaction failed: InvalidOperationException)";
        var redactorEntry = redactorSink.Entries.Should().ContainSingle().Subject;
        redactorEntry.Text.Should().Be($"User {stringPlaceholder} placed order 42");
        redactorEntry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", stringPlaceholder));

        // given: (3) throwing IRedactorProvider
        using var providerSink = new CapturingProvider();
        using var throwingProvider = _Build(providerSink, static services =>
        {
            services.AddHeadlessRedaction();
            services.AddSingleton<IRedactorProvider, ThrowingRedactorProvider>();
        });
        var providerLogger = throwingProvider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when
        LogOrderPlaced(providerLogger, "alice@example.com", 9);

        // then
        var providerEntry = providerSink.Entries.Should().ContainSingle().Subject;
        providerEntry.Text.Should().Be($"User {stringPlaceholder} placed order 9");
        providerEntry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", stringPlaceholder));
    }

    [Fact]
    public void should_redact_classified_logger_message_decimal_buffers_collections_and_iterators_consistently()
    {
        // given: HMAC redactor + ClassifyProperty for the same property names
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services =>
            services.AddHeadlessRedaction(static setup =>
                setup
                    .UseHmac(static hmac =>
                    {
                        hmac.Key = Convert.ToBase64String(new byte[32]);
                        hmac.KeyId = 1;
                    })
                    .ClassifyProperty("Amount", HeadlessDataClassifications.Private)
                    .ClassifyProperty("Code", HeadlessDataClassifications.Private)
                    .ClassifyProperty("Recipients", HeadlessDataClassifications.Private)
            )
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        // when: decimal logged under de-DE and InvariantCulture, alongside ClassifyProperty
        var originalCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            LogClassifiedDecimal(logger, 1234.56m);

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            LogClassifiedDecimal(logger, 1234.56m);
#pragma warning disable CA1848, CA1873 // Compare ClassifyProperty with [LoggerMessage] classified parameter.
            logger.LogInformation("Amount {Amount}", 1234.56m);
#pragma warning restore CA1848, CA1873
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
        }

        // then: one pseudonym regardless of culture, matching ClassifyProperty
        var deAmount = sink.Entries[0]
            .Properties.Single(p => string.Equals(p.Key, "Amount", StringComparison.Ordinal))
            .Value;
        var invAmount = sink.Entries[1]
            .Properties.Single(p => string.Equals(p.Key, "Amount", StringComparison.Ordinal))
            .Value;
        var namedAmount = sink.Entries[2]
            .Properties.Single(p => string.Equals(p.Key, "Amount", StringComparison.Ordinal))
            .Value;
        deAmount.Should().Be(invAmount).And.Be(namedAmount);

        // when: char[] logged via classified parameter vs ClassifyProperty
        sink.Entries.Clear();
        LogClassifiedChars(logger, ['a', 'b', 'c']);
#pragma warning disable CA1848, CA1873 // Compare ClassifyProperty char[] with [LoggerMessage] classified parameter.
        logger.LogInformation("Code {Code}", new[] { 'a', 'b', 'c' });
#pragma warning restore CA1848, CA1873

        // then: char[] yields the same pseudonym as ClassifyProperty (not System.Char[])
        var classifiedCode = sink.Entries[0]
            .Properties.Single(p => string.Equals(p.Key, "Code", StringComparison.Ordinal))
            .Value;
        var namedCode = sink.Entries[1]
            .Properties.Single(p => string.Equals(p.Key, "Code", StringComparison.Ordinal))
            .Value;
        classifiedCode.Should().Be(namedCode);

        // when: string[] logged via classified parameter and via plain name-classified parameter
        sink.Entries.Clear();
        LogClassifiedArray(logger, ["alice@example.com", "bob@example.com"]);
        LogPlainNamedArray(logger, new[] { "alice@example.com", "bob@example.com" });

        // then: property keeps string[] of element pseudonyms; message joins them with ", "
        var arrProp = sink.Entries[0]
            .Properties.Single(p => string.Equals(p.Key, "Recipients", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string[]>()
            .Subject;
        arrProp.Should().HaveCount(2);
        arrProp.Should().NotContain("alice@example.com").And.NotContain("bob@example.com");
        sink.Entries[0].Text.Should().Be($"Notify {string.Join(", ", arrProp)}");

        var plainArrProp = sink.Entries[1]
            .Properties.Single(p => string.Equals(p.Key, "Recipients", StringComparison.Ordinal))
            .Value.Should()
            .BeOfType<string[]>()
            .Subject;
        plainArrProp.Should().Equal(arrProp);
        sink.Entries[1].Text.Should().Be($"Notify {string.Join(", ", plainArrProp)}");

        // when: lazy iterator passed as classified parameter
        sink.Entries.Clear();
        var enumerations = 0;
        var query = new CountingSequence(() => enumerations++);
        LogClassifiedSequence(logger, query);

        // then: iterator is never enumerated and prints its type name
        enumerations.Should().Be(0);
        sink.Entries.Should().ContainSingle().Which.Text.Should().Be($"Items {typeof(CountingSequence)}");
    }

    [Fact]
    public void should_survive_throwing_values_and_not_enumerate_lazy_sequences_when_rewriting_without_a_template()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var scopeEnumerations = 0;
        var logEnumerations = 0;

        // when: scope dictionaries without a template carrying throwing value, throwing collection, and lazy query
        using (
            logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["Email"] = new ThrowingValue() }
            )
        )
        using (
            logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal) { ["Email"] = new ThrowingCollection() }
            )
        )
        using (
            logger.BeginScope(
                new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["Email"] = new CountingSequence(() => scopeEnumerations++),
                }
            )
        )
        {
            // and Log calls without {OriginalFormat} carrying the same three kinds of values
            logger.Log(
                LogLevel.Information,
                default,
                new LogValues(("Email", new ThrowingValue())),
                exception: null,
                static (_, _) => "Updated"
            );
            logger.Log(
                LogLevel.Information,
                default,
                new LogValues(("Email", new ThrowingCollection())),
                exception: null,
                static (_, _) => "Updated"
            );
            logger.Log(
                LogLevel.Information,
                default,
                new LogValues(("Email", new CountingSequence(() => logEnumerations++))),
                exception: null,
                static (_, _) => "Updated"
            );
        }

        // then: neither scope nor log call throws, queries are never enumerated, and "Updated" survives throwing values
        scopeEnumerations.Should().Be(0);
        logEnumerations.Should().Be(0);
        sink.Entries.Should().HaveCount(3);
        sink.Entries[0].Text.Should().Be("Updated");
        sink.Entries[1].Text.Should().Be("Updated");
        sink.Entries[2].Text.Should().Be($"{typeof(LogValues)} (redaction failed: unread sequence)");

        sink.Entries[0]
            .Properties.Should()
            .Contain(
                new KeyValuePair<string, object?>(
                    "Email",
                    $"{typeof(ThrowingValue)} (redaction failed: InvalidOperationException)"
                )
            );
        sink.Entries[1]
            .Properties.Should()
            .Contain(
                new KeyValuePair<string, object?>(
                    "Email",
                    $"{typeof(ThrowingCollection)} (redaction failed: InvalidOperationException)"
                )
            );
        sink.Entries[2]
            .Properties.Should()
            .Contain(new KeyValuePair<string, object?>("Email", typeof(CountingSequence).ToString()));

        // dictionary scope carrying an unread sequence keeps the dictionary's type name rather than unread-sequence error
        sink.ScopeTexts.Should()
            .Contain(typeof(Dictionary<string, object?>).ToString())
            .And.NotContain(text => text.Contains("unread sequence", StringComparison.Ordinal));
    }

    [LoggerMessage(3, LogLevel.Information, "Classified {Value}")]
    private static partial void LogClassifiedObject(ILogger logger, [PrivateData] ThrowingValue value);

    [LoggerMessage(4, LogLevel.Information, "Amount {Amount}")]
    private static partial void LogClassifiedDecimal(ILogger logger, [PrivateData] decimal amount);

    [LoggerMessage(5, LogLevel.Information, "Code {Code}")]
    private static partial void LogClassifiedChars(ILogger logger, [PrivateData] char[] code);

    [LoggerMessage(6, LogLevel.Information, "Notify {Recipients}")]
    private static partial void LogClassifiedArray(ILogger logger, [PrivateData] string[] recipients);

#pragma warning disable LOGGEN036 // Test passes a runtime string[] through an untyped generated parameter so TagArray holds the array directly.
    [LoggerMessage(7, LogLevel.Information, "Notify {Recipients}")]
    private static partial void LogPlainNamedArray(ILogger logger, object recipients);
#pragma warning restore LOGGEN036

    [LoggerMessage(8, LogLevel.Information, "Items {Items}")]
    private static partial void LogClassifiedSequence(ILogger logger, [PrivateData] IEnumerable<string> items);

    private sealed class ThrowingRedactor : Redactor
    {
        public override int GetRedactedLength(ReadOnlySpan<char> input) =>
            throw new InvalidOperationException("redactor failed");

        public override int Redact(ReadOnlySpan<char> source, Span<char> destination) =>
            throw new InvalidOperationException("redactor failed");
    }

    private sealed class ThrowingRedactorProvider : IRedactorProvider
    {
        public Redactor GetRedactor(DataClassificationSet classifications) =>
            throw new InvalidOperationException("provider failed");
    }

    private sealed class CountingSequence(Action onEnumerate) : IEnumerable<string>
    {
        public IEnumerator<string> GetEnumerator()
        {
            onEnumerate();
            yield return "alice@example.com";
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Fact]
    public void should_redact_classified_objects_and_names_in_exception_data_and_inner_exceptions()
    {
        // given: both classification (StarRedactor + ClassifyProperty("Email")) and text pattern registered
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services =>
            services.AddHeadlessRedaction(static setup =>
            {
                _StarPrivateEmail(setup);
                setup.MaskText(@"\b\d{14}\b");
            })
        );
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        var customer = new Customer("alice@example.com", "gold");
        var direct = new InvalidOperationException("failed for 29001011234567");
        direct.Data["Customer"] = customer;
        direct.Data["Email"] = "bob@example.com";
        direct.Data["Order"] = 42;

        var inner = new FormatException("bad input");
        inner.Data["Customer"] = new Customer("inner@example.com", "silver");
        inner.Data["Email"] = "inner-name@example.com";
        var outer = new InvalidOperationException("outer", inner);

        var cleanMember = new TimeoutException("clean timeout");
        var dirtyMember = new InvalidOperationException("dirty member");
        dirtyMember.Data["Customer"] = new Customer("agg@example.com", "bronze");
        var aggregate = new AggregateException("batch failed", cleanMember, dirtyMember);

        var clean = new InvalidOperationException("clean exception");
        clean.Data["Order"] = 99;

        // when
#pragma warning disable CA1848 // Exercise exception logging with classified Data entries across stages.
        logger.LogError(direct, "Direct failed");
        logger.LogError(outer, "Outer failed");
        logger.LogError(aggregate, "Aggregate failed");
        logger.LogError(clean, "Clean failed");
#pragma warning restore CA1848

        // then: (1) both stages together mask the message and redact Data without mutating original
        sink.Entries.Should().HaveCount(4);
        var directCopy = sink.Entries[0].Exception.Should().BeOfType<InvalidOperationException>().Subject;
        directCopy.Should().NotBeSameAs(direct);
        directCopy.Message.Should().Be("failed for ***");
        directCopy.Data["Customer"].Should().Be("Customer { Email = *****, Tier = gold }");
        directCopy.Data["Email"].Should().Be("*****");
        directCopy.Data["Order"].Should().Be(42);
        direct.Data["Customer"].Should().BeSameAs(customer);
        direct.Data["Email"].Should().Be("bob@example.com");

        // (2) inner exception Data is redacted without mutating original inner
        var outerCopy = sink.Entries[1].Exception.Should().BeOfType<InvalidOperationException>().Subject;
        outerCopy.Should().NotBeSameAs(outer);
        outerCopy.InnerException.Should().NotBeSameAs(inner);
        outerCopy.InnerException!.Data["Customer"].Should().Be("Customer { Email = *****, Tier = silver }");
        outerCopy.InnerException.Data["Email"].Should().Be("*****");
        inner.Data["Email"].Should().Be("inner-name@example.com");

        // (3) AggregateException redacts only the dirty member and keeps the clean member as the same instance
        var aggCopy = sink.Entries[2].Exception.Should().BeOfType<AggregateException>().Subject;
        aggCopy.Should().NotBeSameAs(aggregate);
        aggCopy.InnerExceptions[0].Should().BeSameAs(cleanMember);
        aggCopy.InnerExceptions[1].Should().NotBeSameAs(dirtyMember);
        aggCopy.InnerExceptions[1].Data["Customer"].Should().Be("Customer { Email = *****, Tier = bronze }");
        dirtyMember.Data["Customer"].Should().BeOfType<Customer>();

        // (4) clean exception without classified Data stays the exact same instance
        sink.Entries[3].Exception.Should().BeSameAs(clean);
    }

    [Fact]
    public void should_skip_reading_exception_message_for_classification_only_and_preserve_original_type_name_across_both_stages()
    {
        // given: (1) classification only
        using var classifySink = new CapturingProvider();
        using var classifyProvider = _Build(classifySink, static services =>
            services.AddHeadlessRedaction(_StarPrivateEmail)
        );
        var classifyLogger = classifyProvider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var messageReads = 0;
        var countingException = new CountingMessageException(() => messageReads++);
        var throwingDataException = new ThrowingDataException();

        // given: (2) both classification and text redaction
        using var bothSink = new CapturingProvider();
        using var bothProvider = _Build(bothSink, static services =>
            services.AddHeadlessRedaction(static setup =>
            {
                _StarPrivateEmail(setup);
                setup.MaskText(@"\b\d{14}\b");
            })
        );
        var bothLogger = bothProvider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var doubleFallbackException = new OwnDataAndMessageException("secret 29001011234567");
        doubleFallbackException.Data["Customer"] = new Customer("alice@example.com", "gold");

        // when
#pragma warning disable CA1848 // Exercise exception logging with classification only and with both stages.
        classifyLogger.LogError(countingException, "Counting failed");
        classifyLogger.LogError(throwingDataException, "Throwing data failed");
        bothLogger.LogError(doubleFallbackException, "Both stages failed");
#pragma warning restore CA1848

        // then: (1) classification only never reads Message on a clean exception and contains throwing Data
        messageReads.Should().Be(0);
        classifySink.Entries.Should().HaveCount(2);
        classifySink.Entries[0].Exception.Should().BeSameAs(countingException);
        var failedData = classifySink.Entries[1].Exception.Should().BeOfType<RedactedException>().Subject;
        failedData.OriginalTypeName.Should().Be(typeof(ThrowingDataException).FullName);
        failedData
            .Message.Should()
            .Be($"{typeof(ThrowingDataException)} (redaction failed: InvalidOperationException)");
        failedData.InnerExceptions.Should().BeEmpty();
        failedData.Data.Count.Should().Be(0);

        // (2) both stages fall back to RedactedException while keeping the original exception's type name
        var redacted = bothSink
            .Entries.Should()
            .ContainSingle()
            .Which.Exception.Should()
            .BeOfType<RedactedException>()
            .Subject;
        redacted.OriginalTypeName.Should().Be(typeof(OwnDataAndMessageException).FullName);
        redacted.Message.Should().Be("secret ***");
        redacted.Data["Customer"].Should().Be("Customer { Email = *****, Tier = gold }");
    }

    private sealed class CountingMessageException(Action onRead) : Exception("clean")
    {
        public override string Message
        {
            get
            {
                onRead();
                return base.Message;
            }
        }
    }

    private sealed class ThrowingDataException() : Exception("clean")
    {
        public override System.Collections.IDictionary Data => throw new InvalidOperationException("data failed");
    }

    private sealed class OwnDataAndMessageException(string message) : Exception
    {
        private readonly System.Collections.Hashtable _entries = [];

        public override string Message => message;

        public override System.Collections.IDictionary Data => _entries;
    }

    [Fact]
    public void should_redact_non_list_pair_states_objects_and_classified_pair_lists_in_log_and_scope()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        static IEnumerable<KeyValuePair<string, object?>> pairIterator()
        {
            yield return new("Email", "iter@example.com");
        }

        var cleanDict = new Dictionary<string, object?>(StringComparer.Ordinal) { ["Order"] = 42 };
        var cleanObj = new CleanState("safe");
        var classifiedList = new ClassifiedPairList("list@example.com", ("Order", 7));
        var classifiedListScope = new ClassifiedPairList("scope-list@example.com", ("Order", 8));

        // when: dictionaries, iterator, struct enumerable, classified object, string state, classified list, and clean guards
        logger.Log(
            LogLevel.Information,
            default,
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["Email"] = "dict@example.com" },
            exception: null,
            static (_, _) => "dict@example.com updated"
        );
        logger.Log(
            LogLevel.Information,
            default,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["Email"] = "strdict@example.com" },
            exception: null,
            static (_, _) => "strdict@example.com updated"
        );
        logger.Log(LogLevel.Information, default, pairIterator(), exception: null, static (_, _) =>
            "iter@example.com updated"
        );
        logger.Log(
            LogLevel.Information,
            default,
            new StructEnumerablePairs("struct@example.com"),
            exception: null,
            static (_, _) => "struct@example.com updated"
        );
        var customer = new Customer("obj@example.com", "gold");
        logger.Log(LogLevel.Information, default, customer, exception: null, static (s, _) => $"Loaded {s}");
        logger.Log(LogLevel.Information, default, "plain string state", exception: null, static (s, _) => s);
        logger.Log(LogLevel.Information, default, classifiedList, exception: null, static (s, _) => $"List {s}");
        using (logger.BeginScope(classifiedListScope))
        {
            logger.Log(LogLevel.Information, default, cleanDict, exception: null, static (_, _) => "clean dict");
        }

        logger.Log(LogLevel.Information, default, cleanObj, exception: null, static (_, _) => "clean obj");

        // then
        sink.Entries.Should().HaveCount(9);
        sink.Entries[0].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", "*****"));
        sink.Entries[0].Text.Should().Be("***** updated");

        sink.Entries[1].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", "*****"));
        sink.Entries[1].Text.Should().Be("***** updated");

        sink.Entries[2].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", "*****"));
        sink.Entries[2].Text.Should().Be("***** updated");

        sink.Entries[3].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", "*****"));
        sink.Entries[3].Text.Should().Be("***** updated");

        sink.Entries[4]
            .State.Should()
            .BeOfType<string>()
            .Which.Should()
            .Contain("*****")
            .And.NotContain("obj@example.com");
        sink.Entries[4].Text.Should().Be("Loaded Customer { Email = *****, Tier = gold }");

        sink.Entries[5].State.Should().Be("plain string state");
        sink.Entries[5].Text.Should().Be("plain string state");

        var classifiedListName = typeof(ClassifiedPairList).ToString();
        sink.Entries[6].State.Should().Be(classifiedListName);
        sink.Entries[6].Text.Should().Be($"List {classifiedListName}");

        sink.ScopeObjects.Should().ContainSingle().Which.Should().Be(classifiedListName);

        // guards: clean dictionary and clean object reach the provider as the exact same instance
        sink.Entries[7].State.Should().BeSameAs(cleanDict);
        sink.Entries[8].State.Should().BeSameAs(cleanObj);
    }

    private sealed record CleanState(string Label);

    private readonly struct StructEnumerablePairs(string email) : IEnumerable<KeyValuePair<string, object?>>
    {
        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator()
        {
            yield return new("Email", email);
        }

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ClassifiedPairList(string email, params (string Key, object? Value)[] pairs)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs =
        [
            .. pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value)),
        ];

        [PrivateData]
        public string Email { get; } = email;

        public int Count => _pairs.Length;

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"ClassifiedPairList({Email})";
    }

    [Fact]
    public void should_project_own_classified_members_of_pair_lists_even_when_a_pair_matches_and_keep_harmless_pair_records()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");

        var bothLogToString = new ClassifiedPairList("own-1@example.com", ("Email", "pair-1@example.com"));
        var bothLogPairValue = new ClassifiedPairList("own-2@example.com", ("Email", "pair-2@example.com"));
        var bothScope = new ClassifiedPairList("own-scope@example.com", ("Email", "pair-scope@example.com"));
        var unsafeMemberDirty = new PairListWithOwner(new Customer("owner@example.com", "gold"), ("Order", 7));
        var unsafeMemberClean = new PairListWithOwner("safe", ("Order", 7));
        var harmlessEnumRecord = new HarmlessEnumerablePairRecord("safe", ("Order", 1));
        var harmlessLargeRecord = new HarmlessListPairRecord(
            "safe",
            [.. Enumerable.Range(0, 120).Select(static i => ($"K{i}", (object?)i))]
        );

        // when
        logger.Log(LogLevel.Information, default, bothLogToString, exception: null, static (s, _) => $"List {s}");
        logger.Log(LogLevel.Information, default, bothLogPairValue, exception: null, static (s, _) =>
            $"List {s} for {s[0].Value}"
        );
        logger.Log(LogLevel.Information, default, bothLogPairValue, exception: null, static (s, _) =>
            $"Pair {s[0].Value}"
        );
        logger.Log(LogLevel.Information, default, unsafeMemberDirty, exception: null, static (s, _) => $"Owner {s}");
        logger.Log(LogLevel.Information, default, unsafeMemberClean, exception: null, static (_, _) => "clean owner");
        logger.Log(LogLevel.Information, default, harmlessEnumRecord, exception: null, static (_, _) => "enum record");
        logger.Log(LogLevel.Information, default, harmlessLargeRecord, exception: null, static (_, _) =>
            "large record"
        );
        using (logger.BeginScope(bothScope))
        using (logger.BeginScope(harmlessEnumRecord))
        using (logger.BeginScope(harmlessLargeRecord))
        {
            logger.Log(LogLevel.Information, default, "inside", exception: null, static (s, _) => s);
        }

        // then
        var classifiedListName = typeof(ClassifiedPairList).ToString();
        var ownerListName = typeof(PairListWithOwner).ToString();

        sink.Entries.Should().HaveCount(8);
        sink.Entries[0].State.Should().Be(classifiedListName);
        sink.Entries[0].Text.Should().Be($"List {classifiedListName}");

        sink.Entries[1].State.Should().Be(classifiedListName);
        sink.Entries[1].Text.Should().Be($"List {classifiedListName} for *****");

        sink.Entries[2].State.Should().Be(classifiedListName);
        sink.Entries[2].Text.Should().Be("Pair *****");

        sink.Entries[3].State.Should().Be(ownerListName);
        sink.Entries[3].Text.Should().Be($"Owner {ownerListName}");

        sink.Entries[4].State.Should().BeSameAs(unsafeMemberClean);
        sink.Entries[5].State.Should().BeSameAs(harmlessEnumRecord);
        sink.Entries[6].State.Should().BeSameAs(harmlessLargeRecord);

        sink.AllScopeObjects.Should().HaveCount(3).And.HaveElementAt(0, classifiedListName);
        sink.AllScopeObjects[1].Should().BeSameAs(harmlessEnumRecord);
        sink.AllScopeObjects[2].Should().BeSameAs(harmlessLargeRecord);
    }

    [Fact]
    public void should_contain_a_type_whose_classification_attribute_throws_in_its_constructor()
    {
        // given
        using var sink = new CapturingProvider();
        using var provider = _Build(sink, static services => services.AddHeadlessRedaction(_StarPrivateEmail));
        var logger = provider.GetRequiredService<ILoggerFactory>().CreateLogger("App");
        var badValue = new ThrowingMetadataValue();
        var badPairs = new ThrowingMetadataPairList(("Order", 7));

        // when: as a hole value, as a scope, and as a list-of-pairs state
        using (logger.BeginScope(badValue))
        {
#pragma warning disable CA1848, CA1873 // Exercise template hole logging for a type whose metadata attribute throws.
            logger.LogInformation("Item {Item}", badValue);
#pragma warning restore CA1848, CA1873
        }

        logger.Log(LogLevel.Information, default, badPairs, exception: null, static (s, _) => $"List {s}");

        // then
        var badValuePlaceholder = $"{typeof(ThrowingMetadataValue)} (redaction failed: InvalidOperationException)";
        var badPairsPlaceholder = $"{typeof(ThrowingMetadataPairList)} (redaction failed: InvalidOperationException)";

        sink.ScopeObjects.Should().ContainSingle().Which.Should().Be(badValuePlaceholder);
        sink.Entries.Should().HaveCount(2);
        sink.Entries[0].Text.Should().Be($"Item {badValuePlaceholder}");
        sink.Entries[0].Properties.Should().Contain(new KeyValuePair<string, object?>("Item", badValuePlaceholder));
        sink.Entries[1].State.Should().Be(badPairsPlaceholder);
        sink.Entries[1].Text.Should().Be($"List {badPairsPlaceholder}");
    }

    private sealed class PairListWithOwner(object? owner, params (string Key, object? Value)[] pairs)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs =
        [
            .. pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value)),
        ];

        public object? Owner { get; } = owner;

        public int Count => _pairs.Length;

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => $"PairListWithOwner({Owner})";
    }

    private sealed record HarmlessEnumerablePairRecord : IEnumerable<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs;

        public HarmlessEnumerablePairRecord(string label, params (string Key, object? Value)[] pairs)
        {
            Label = label;
            _pairs = [.. pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value))];
        }

        public string Label { get; }

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record HarmlessListPairRecord : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs;

        public HarmlessListPairRecord(string label, (string Key, object? Value)[] pairs)
        {
            Label = label;
            _pairs = [.. pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value))];
        }

        public string Label { get; }

        public int Count => _pairs.Length;

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Property)]
    private sealed class ThrowingClassificationAttribute : DataClassificationAttribute
    {
        public ThrowingClassificationAttribute()
            : base(HeadlessDataClassifications.Private) => throw new InvalidOperationException("attribute failed");
    }

    [ThrowingClassification]
    private sealed class ThrowingMetadataValue
    {
        public override string ToString() => "raw secret";
    }

    [ThrowingClassification]
    private sealed class ThrowingMetadataPairList(params (string Key, object? Value)[] pairs)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _pairs =
        [
            .. pairs.Select(static p => new KeyValuePair<string, object?>(p.Key, p.Value)),
        ];

        public int Count => _pairs.Length;

        public KeyValuePair<string, object?> this[int index] => _pairs[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_pairs).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => "raw pair secret";
    }

    private sealed class ThrowingValue
    {
#pragma warning disable CA1065 // Fixture intentionally throws in ToString to verify template containment.
        public override string ToString() => throw new InvalidOperationException("value failed");
#pragma warning restore CA1065
    }

    private sealed class ThrowingCollection : IReadOnlyCollection<int>
    {
        public int Count => 1;

        public IEnumerator<int> GetEnumerator() => throw new InvalidOperationException("enumerator failed");

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed class ThrowingPathRedactor : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted) =>
            throw new InvalidOperationException("path redactor failed");
    }

    private sealed class CountingPathRedactor(string prefix, Action onCall) : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            onCall();

            if (path.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                redacted = prefix + "/***";
                return true;
            }

            redacted = null;
            return false;
        }
    }

    private sealed class DisabledLevelProvider(LogLevel disabledLevel) : ILoggerFactory
    {
        public int ReceivedCount { get; private set; }

        public List<Entry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this, disabledLevel);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        private sealed class Logger(DisabledLevelProvider owner, LogLevel disabledLevel) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != disabledLevel;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                owner.ReceivedCount++;
                var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                    ? (IReadOnlyList<KeyValuePair<string, object?>>)[.. values]
                    : [];
                owner.Entries.Add(new Entry(eventId.Name, formatter(state, exception), properties, state, exception));
            }
        }
    }

    private static ServiceProvider _Build(CapturingProvider sink, Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.ClearProviders().AddProvider(sink));
        configure(services);
        services.AddHeadlessRedaction();

        return services.BuildServiceProvider();
    }

    private static async Task _RunStartupValidatorsAsync(IServiceProvider provider)
    {
        foreach (var validator in provider.GetServices<IHeadlessStartupValidator>())
        {
            await validator.ValidateAsync(AbortToken);
        }
    }

    private sealed class StarRedactor : Redactor
    {
        public override int GetRedactedLength(ReadOnlySpan<char> input) => 5;

        public override int Redact(ReadOnlySpan<char> source, Span<char> destination)
        {
            "*****".AsSpan().CopyTo(destination);

            return 5;
        }
    }

    private sealed class PrefixPathRedactor(string prefix) : ILogPathRedactor
    {
        public bool TryRedact(string path, [NotNullWhen(true)] out string? redacted)
        {
            if (path.StartsWith(prefix + "/", StringComparison.Ordinal))
            {
                redacted = prefix + "/***";

                return true;
            }

            redacted = null;

            return false;
        }
    }

    private sealed class LogValues(params (string Key, object? Value)[] values)
        : IReadOnlyList<KeyValuePair<string, object?>>
    {
        private readonly KeyValuePair<string, object?>[] _values =
        [
            .. values.Select(v => KeyValuePair.Create(v.Key, v.Value)),
        ];

        public int Count => _values.Length;

        public KeyValuePair<string, object?> this[int index] => _values[index];

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() =>
            ((IEnumerable<KeyValuePair<string, object?>>)_values).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private sealed record Entry(
        string? EventName,
        string Text,
        IReadOnlyList<KeyValuePair<string, object?>> Properties,
        object? State = null,
        Exception? Exception = null
    );

    // Records what a structured provider keeps: the rendered text, and the state's values copied out during the call,
    // which is when the generator's thread-local state is still valid.
    private sealed class CapturingProvider : ILoggerProvider, ISupportExternalScope
    {
        private IExternalScopeProvider? _scopes;

        public List<Entry> Entries { get; } = [];

        public List<IReadOnlyList<KeyValuePair<string, object?>>> Scopes { get; } = [];

        // A scope that is not a key/value list, kept as the provider received it.
        public List<object?> ScopeObjects { get; } = [];

        // Every scope object in push order, key/value lists included.
        public List<object?> AllScopeObjects { get; } = [];

        public List<string> ScopeTexts { get; } = [];

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

        public void Dispose() { }

        private sealed class Logger(CapturingProvider owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => owner._scopes?.Push(state);

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter
            )
            {
                var properties = state is IEnumerable<KeyValuePair<string, object?>> values
                    ? (IReadOnlyList<KeyValuePair<string, object?>>)
                        [.. values.Where(v => !string.Equals(v.Key, "{OriginalFormat}", StringComparison.Ordinal))]
                    : [];

                owner._scopes?.ForEachScope(
                    static (scope, owner) =>
                    {
                        owner.AllScopeObjects.Add(scope);

                        if (scope is IEnumerable<KeyValuePair<string, object?>> values)
                        {
                            owner.Scopes.Add([.. values]);
                        }
                        else
                        {
                            owner.ScopeObjects.Add(scope);
                        }

                        if (scope?.ToString() is { } text)
                        {
                            owner.ScopeTexts.Add(text);
                        }
                    },
                    owner
                );

                owner.Entries.Add(new Entry(eventId.Name, formatter(state, exception), properties, state, exception));
            }
        }
    }
}
