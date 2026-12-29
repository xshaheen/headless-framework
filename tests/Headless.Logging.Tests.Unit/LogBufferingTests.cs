// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Logging;
using Headless.MultiTenancy;
using Headless.Testing.Tests;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Buffering;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>
/// A Debug entry an app keeps in Microsoft's global log buffer, to emit only when something goes wrong, reaches the
/// provider when the buffer is flushed, under the Headless logging profile, exactly as it would without it.
/// </summary>
public sealed partial class LogBufferingTests : TestBase
{
    private const string _Message = "buffered debug detail";
    private const string _NationalId = "29001011234567";

    [Fact]
    public void should_deliver_a_buffered_debug_entry_on_flush_when_the_provider_itself_starts_at_information()
    {
        // given: the filter lets Debug through to the buffer, and the provider enables Information and above only
        using var sink = new LevelSink(LogLevel.Information);
        using var host = _Build(sink, filterMinimum: LogLevel.Debug);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests.Buffer");

        // when
        logger.LogDebug(_Message);
        sink.Messages.Should().BeEmpty("a buffered entry waits for the flush");
        host.Services.GetRequiredService<GlobalLogBuffer>().Flush();

        // then
        sink.Messages.Should().ContainSingle().Which.Should().Be(_Message);
    }

    [Fact]
    public void should_keep_the_tenant_once_on_a_buffered_entry_whose_template_has_a_tenant_hole()
    {
        // given
        using var sink = new LevelSink(LogLevel.Information);
        using var host = _Build(sink, filterMinimum: LogLevel.Debug);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests.Buffer");

        // when: enrichment runs when the entry is buffered, so the duplicate check must see it then
        using (host.Services.GetRequiredService<ICurrentTenant>().Change("acme"))
        {
#pragma warning disable CA1848, CA2254 // The message-template overload is what the test exercises.
            logger.LogDebug("Switching to tenant '{TenantId}'", "globex");
#pragma warning restore CA1848, CA2254
        }

        host.Services.GetRequiredService<GlobalLogBuffer>().Flush();

        // then
        var keys = sink.Keys.Should().ContainSingle().Subject;
        keys.Count(k => string.Equals(k, "TenantId", StringComparison.Ordinal)).Should().Be(1);
    }

    [Fact]
    public void should_deliver_no_debug_entry_when_the_logging_filter_drops_debug_before_the_buffer()
    {
        // given: the filter's minimum is Information, so Debug never reaches the buffer, with or without the profile
        using var sink = new LevelSink(LogLevel.Trace);
        using var host = _Build(sink, filterMinimum: LogLevel.Information);
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests.Buffer");

        // when
        logger.LogDebug(_Message);
        host.Services.GetRequiredService<GlobalLogBuffer>().Flush();

        // then
        sink.Messages.Should().BeEmpty();
    }

    [Fact]
    public void should_redact_classified_objects_names_parameters_and_text_patterns_before_buffering_disabled_levels()
    {
        // given: Debug is below the provider's own minimum (Information) so only the global buffer holds these entries
        using var sink = new LevelSink(LogLevel.Information);
        using var host = _Build(sink, filterMinimum: LogLevel.Debug, static setup =>
            setup.ClassifyProperty("Email", HeadlessDataClassifications.Private).MaskText(@"\b\d{14}\b")
        );
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests.Buffer");

        // when: all six redaction paths run at Debug while inner.IsEnabled(Debug) is false
#pragma warning disable CA1848, CA1873, CA2254 // Exercise buffered template, object, property, and exception logging.
        logger.LogDebug("Loaded {Customer}", new BufferedCustomer("alice@example.com", "gold"));
        logger.LogDebug("Signed in {Email}", "bob@example.com");
        LogClassifiedDebug(logger, "carol@example.com");
        logger.LogDebug($"Pattern in message {_NationalId}");
        logger.LogDebug("Pattern in property {Citizen}", _NationalId);
        logger.LogDebug(new InvalidOperationException($"Failure for {_NationalId}"), "Failed");
#pragma warning restore CA1848, CA1873, CA2254

        sink.Entries.Should().BeEmpty("buffered entries must not emit before Flush");
        host.Services.GetRequiredService<GlobalLogBuffer>().Flush();

        // then: every flushed entry is redacted and no raw secret reaches the provider
        sink.Entries.Should().HaveCount(6);

        sink.Entries[0].Message.Should().Be("Loaded BufferedCustomer { Email = , Tier = gold }");
        sink.Entries[0]
            .Properties.Should()
            .Contain(new KeyValuePair<string, object?>("Customer", "BufferedCustomer { Email = , Tier = gold }"));

        sink.Entries[1].Message.Should().Be("Signed in ");
        sink.Entries[1].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", string.Empty));

        sink.Entries[2].Message.Should().Be("Classified debug ");
        sink.Entries[2].Properties.Should().Contain(new KeyValuePair<string, object?>("Email", string.Empty));

        sink.Entries[3].Message.Should().Be("Pattern in message ***");

        sink.Entries[4].Message.Should().Be("Pattern in property ***");
        sink.Entries[4].Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));

        sink.Entries[5].Exception!.Message.Should().Be("Failure for ***");
    }

    [Fact]
    public void should_redact_buffered_entries_on_plain_add_logging_when_add_headless_redaction_is_called_after_add_global_buffer()
    {
        // given: on plain AddLogging(), AddGlobalBuffer adds ExtendedLoggerFactory after an earlier AddHeadlessRedaction(),
        // so calling AddHeadlessRedaction() again re-wraps it and redacts buffered disabled-level entries
        using var sink = new LevelSink(LogLevel.Information);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders().AddProvider(sink).SetMinimumLevel(LogLevel.Debug);
        builder.Services.AddHeadlessRedaction(static setup =>
            setup.ClassifyProperty("Email", HeadlessDataClassifications.Private).MaskText(@"\b\d{14}\b")
        );
        builder.Logging.AddGlobalBuffer(LogLevel.Debug);
        builder.Services.AddHeadlessRedaction();

        using var host = builder.Build();
        var logger = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Tests.Buffer");

        // when
#pragma warning disable CA1848, CA1873, CA2254 // Exercise buffered logging after re-wrapping AddGlobalBuffer.
        logger.LogDebug("Signed in {Email} with {Citizen}", "alice@example.com", _NationalId);
#pragma warning restore CA1848, CA1873, CA2254
        sink.Entries.Should().BeEmpty("buffered entries must not emit before Flush");
        host.Services.GetRequiredService<GlobalLogBuffer>().Flush();

        // then
        var entry = sink.Entries.Should().ContainSingle().Subject;
        entry.Message.Should().Be("Signed in  with ***");
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Email", string.Empty));
        entry.Properties.Should().Contain(new KeyValuePair<string, object?>("Citizen", "***"));
    }

    [LoggerMessage(1, LogLevel.Debug, "Classified debug {Email}", SkipEnabledCheck = true)]
    private static partial void LogClassifiedDebug(ILogger logger, [PrivateData] string email);

    private sealed record BufferedCustomer([property: PrivateData] string Email, string Tier);

    private static IHost _Build(
        LevelSink sink,
        LogLevel filterMinimum,
        Action<HeadlessRedactionSetupBuilder>? configureRedaction = null
    )
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.AddHeadlessLogging();
        if (configureRedaction is not null)
        {
            builder.Services.AddHeadlessRedaction(configureRedaction);
        }

        builder.Logging.ClearProviders().AddProvider(sink).SetMinimumLevel(filterMinimum);
        builder.Logging.AddGlobalBuffer(LogLevel.Debug);
        builder.Services.AddSingleton<ICurrentTenantAccessor>(AsyncLocalCurrentTenantAccessor.Instance);
        builder.Services.AddSingleton<ICurrentTenant, CurrentTenant>();

        return builder.Build();
    }

    private sealed record CapturedEntry(
        string Message,
        IReadOnlyList<string> Keys,
        IReadOnlyList<KeyValuePair<string, object?>> Properties,
        Exception? Exception
    );

    /// <summary>A provider that enables only levels at or above its own minimum, as a sink with its own threshold does.</summary>
    private sealed class LevelSink(LogLevel minimum) : ILoggerProvider, ILogger
    {
        private readonly ConcurrentQueue<CapturedEntry> _entries = new();

        public IReadOnlyList<CapturedEntry> Entries => [.. _entries];

        public IReadOnlyList<string> Messages => [.. _entries.Select(static e => e.Message)];

        public IReadOnlyList<IReadOnlyList<string>> Keys => [.. _entries.Select(static e => e.Keys)];

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= minimum;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            IReadOnlyList<KeyValuePair<string, object?>> properties = state
                is IEnumerable<KeyValuePair<string, object?>> pairs
                ? [.. pairs]
                : [];
            List<string> keys = [.. properties.Select(static p => p.Key)];
            _entries.Enqueue(new CapturedEntry(formatter(state, exception), keys, properties, exception));
        }

        public void Dispose() { }
    }
}
