// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using Headless.Hosting;
using Headless.Logging;
using Headless.Testing.Tests;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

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
    public void should_skip_redaction_work_for_disabled_levels_while_still_forwarding_to_inner_logger()
    {
        // given: an inner logger that reports Debug as disabled (e.g. a log buffer that still records disabled calls)
        using var sink = new DisabledLevelProvider(disabledLevel: LogLevel.Debug);
        var pathCalls = 0;
        var services = new ServiceCollection();
        services.AddSingleton<ILoggerFactory>(sink);
        services.AddSingleton<ILogPathRedactor>(new CountingPathRedactor("/files", () => pathCalls++));
        services.AddHeadlessRedaction(setup => setup.ClassifyProperty("Email", HeadlessDataClassifications.Private));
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

        // then: inner.Log still ran (for buffering), but neither path redactor nor formatter ran
        sink.ReceivedCount.Should().Be(1);
        pathCalls.Should().Be(0);
        formatterCalls.Should().Be(0);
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
            ) => owner.ReceivedCount++;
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
        IReadOnlyList<KeyValuePair<string, object?>> Properties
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
                        if (scope is IEnumerable<KeyValuePair<string, object?>> values)
                        {
                            owner.Scopes.Add([.. values]);
                        }
                        else
                        {
                            owner.ScopeObjects.Add(scope);
                        }
                    },
                    owner
                );

                owner.Entries.Add(new Entry(eventId.Name, formatter(state, exception), properties));
            }
        }
    }
}
