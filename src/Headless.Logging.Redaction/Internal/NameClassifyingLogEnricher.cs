// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.Diagnostics.Enrichment;

namespace Headless.Logging.Internal;

/// <summary>
/// Passes every tag an enricher adds through the classified property names before the tag reaches a provider.
/// </summary>
/// <remarks>
/// Microsoft's logger adds enrichment tags after the redacting logger has already handled the entry, so an enricher's
/// own values would otherwise reach providers raw, whichever library wrote the enricher.
/// </remarks>
internal sealed class NameClassifyingLogEnricher(ILogEnricher inner, LogPropertyRedactors redactors) : ILogEnricher
{
    public void Enrich(IEnrichmentTagCollector collector)
    {
        var classifying = NameClassifyingTagCollector.Rent(collector, redactors);

        try
        {
            inner.Enrich(classifying);
        }
        finally
        {
            classifying.Return();
        }
    }
}

/// <inheritdoc cref="NameClassifyingLogEnricher"/>
internal sealed class NameClassifyingStaticLogEnricher(IStaticLogEnricher inner, LogPropertyRedactors redactors)
    : IStaticLogEnricher
{
    // Static enrichers run once per logger, so a fresh collector costs nothing per entry.
    public void Enrich(IEnrichmentTagCollector collector) =>
        inner.Enrich(new NameClassifyingTagCollector { Inner = collector, Redactors = redactors });
}

internal sealed class NameClassifyingTagCollector : IEnrichmentTagCollector
{
    // Dynamic enrichers run on every entry; keeping one idle collector per thread avoids per-entry allocations.
    // Taken out of the thread slot while in use so a nested log call on the same thread gets its own collector.
    [ThreadStatic]
    private static NameClassifyingTagCollector? _cached;

    public IEnrichmentTagCollector Inner { get; set; } = null!;

    public LogPropertyRedactors Redactors { get; set; } = null!;

    public static NameClassifyingTagCollector Rent(IEnrichmentTagCollector inner, LogPropertyRedactors redactors)
    {
        var collector = _cached ?? new NameClassifyingTagCollector();
        _cached = null;
        collector.Inner = inner;
        collector.Redactors = redactors;

        return collector;
    }

    public void Return()
    {
        // Let go of this host's objects before returning to the thread slot, so a disposed host's provider collector
        // and redactors never stay reachable until the thread enriches again.
        Inner = null!;
        Redactors = null!;
        _cached ??= this;
    }

    public void Add(string tagName, object tagValue)
    {
        if (!Redactors.TryGetRedactor(tagName, out var redactor))
        {
            Inner.Add(tagName, tagValue);

            return;
        }

        Inner.Add(tagName, LogPropertyRedactors.Redact(redactor, tagValue));
    }
}
