// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless.Checks;
using Headless.Hosting;
using Microsoft.Extensions.Options;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace Headless.Messaging.Nats;

/// <summary>
/// Resolves, creates, reconciles, and checks the JetStream streams Headless messages live on. A message lives on the
/// declared stream (<see cref="NatsMessagingOptions.Streams"/>) whose subjects cover its subject, or on a stream derived
/// from its name. <c>resources provision</c> and a runtime subscription create and reconcile streams; the topology check
/// only reads them.
/// </summary>
/// <param name="options">The NATS options.</param>
/// <param name="externalSubjects">The contract lanes bound to a foreign subject, which live on a declared stream only.</param>
internal sealed class NatsStreamProvisioner(
    IOptions<NatsMessagingOptions> options,
    NatsExternalSubjects? externalSubjects = null
)
{
    private readonly NatsMessagingOptions _options = Argument.IsNotNull(options.Value);
    private readonly NatsExternalSubjects _externalSubjects = externalSubjects ?? NatsExternalSubjects.Empty;

    // Resolving a name walks every declared subject pattern and builds a derived spec, which every publish would
    // otherwise repeat. The result depends only on the stream catalog and the external bindings, both configured before
    // the host starts, so nothing evicts it; a catalog changed after the first publish is not seen. A failed resolution
    // throws out of GetOrAdd and stores nothing, so it fails again on every call.
    private readonly ConcurrentDictionary<(MessageLane Lane, string Name, bool Sharded), NatsStreamSpec> _resolved =
        new();

    /// <summary>The host isolation prefix every derived subject and stream carries, or empty for none.</summary>
    public string HostPrefix => _options.HostPrefix;

    /// <summary>The streams the catalog declares with <see cref="NatsStreamCatalog.Own"/>.</summary>
    public IEnumerable<NatsStreamSpec> OwnedDeclaredStreams => _options.Streams.Streams.Where(stream => stream.Owned);

    /// <summary>Returns the stream key of a message name: its first dot-separated segment.</summary>
    public static string StreamKey(string messageName)
    {
        var dot = messageName.IndexOf('.', StringComparison.Ordinal);

        return dot < 0 ? messageName : messageName[..dot];
    }

    /// <summary>
    /// Returns the logical subjects (without the lane prefix) a derived stream must carry for
    /// <paramref name="messageNames"/>, whose stream key is <paramref name="streamKey"/>.
    /// </summary>
    /// <remarks>
    /// A name that extends the key (<c>{key}.…</c>) contributes the key's wildcard, <c>{key}.&gt;</c>, rather than its own
    /// subject, which also covers its shards. Every host then asks for the same subject whichever of those names it
    /// publishes or consumes, so the stream one service provisions covers every later one. The bare key is added only for a name equal to it, plus
    /// the wildcard when that name is sharded, so an operator stream provisioned as <c>{key}.&gt;</c> verifies cleanly.
    /// </remarks>
    public static IReadOnlyList<string> BuildStreamSubjects(
        string streamKey,
        IEnumerable<string> messageNames,
        ISet<string> shardedMessageNames
    )
    {
        Argument.IsNotNullOrWhiteSpace(streamKey);
        Argument.IsNotNull(messageNames);
        Argument.IsNotNull(shardedMessageNames);

        var subjects = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keyPrefix = streamKey + ".";

        foreach (var messageName in messageNames)
        {
            if (messageName.StartsWith(keyPrefix, StringComparison.Ordinal))
            {
                add(keyPrefix + ">");
                continue;
            }

            add(messageName);

            if (shardedMessageNames.Contains(messageName))
            {
                add(messageName + ".>");
            }
        }

        return subjects;

        void add(string subject)
        {
            if (seen.Add(subject))
            {
                subjects.Add(subject);
            }
        }
    }

    /// <summary>
    /// Returns the stream <paramref name="messageName"/> lives on: the declared stream whose subjects cover its subject
    /// or its external subject filter, or the stream derived from its name, carrying the subjects this message needs.
    /// </summary>
    public NatsStreamSpec Resolve(MessageLane lane, string messageName, bool isSharded = false)
    {
        return _resolved.GetOrAdd(
            (lane, messageName, isSharded),
            static (key, self) => self._ResolveUncached(key.Lane, key.Name, key.Sharded),
            this
        );
    }

    private NatsStreamSpec _ResolveUncached(MessageLane lane, string messageName, bool isSharded)
    {
        if (_FindDeclared(lane, messageName) is { } declared)
        {
            return declared;
        }

        var key = StreamKey(messageName);
        var sharded = new HashSet<string>(StringComparer.Ordinal);
        if (isSharded)
        {
            sharded.Add(messageName);
        }

        return _Derived(lane, key, BuildStreamSubjects(key, [messageName], sharded));
    }

    /// <summary>Returns the name of the stream <paramref name="messageName"/> lives on.</summary>
    public string StreamName(MessageLane lane, string messageName) => Resolve(lane, messageName).Name;

    /// <summary>Creates or reconciles the streams for <paramref name="messageNames"/> on <paramref name="lane"/>.</summary>
    /// <exception cref="InvalidOperationException">
    /// A stream diverges in a field JetStream cannot change in place, a bound stream does not carry its declared
    /// subjects, or a callback tried to change stream identity.
    /// </exception>
    /// <exception cref="ResourceProvisioningException">A bound stream does not exist.</exception>
    public async Task EnsureAsync(
        INatsJSContext js,
        MessageLane lane,
        IReadOnlyCollection<string> messageNames,
        ISet<string> shardedMessageNames,
        CancellationToken cancellationToken
    )
    {
        foreach (var spec in ResolveGroups(lane, messageNames, shardedMessageNames))
        {
            await EnsureStreamAsync(js, lane, spec, cancellationToken).ConfigureAwait(false);
        }
    }

    private NatsStreamSpec? _FindDeclared(MessageLane lane, string messageName)
    {
        if (_externalSubjects.Find(lane, messageName) is { } external)
        {
            // Startup already refused a filter no declared stream covers; a foreign subject never gets a derived stream.
            return _options.Streams.Streams.FirstOrDefault(stream =>
                    stream.Subjects.Any(pattern => NatsStreamReconciliation.Covers(pattern, external.Filter))
                )
                ?? throw new InvalidOperationException(
                    $"No stream declared in NatsMessagingOptions.Streams covers NATS external subject '{external.Filter}' "
                        + $"of message '{messageName}' on the {lane} lane."
                );
        }

        var subject = NatsPhysicalAddress.Subject(_options.HostPrefix, lane, messageName);

        // Declared subjects never overlap one another (the catalog refuses it), so at most one stream matches.
        return _options.Streams.Streams.FirstOrDefault(stream =>
            stream.Subjects.Any(pattern => NatsStreamReconciliation.Matches(pattern, subject))
        );
    }

    /// <summary>
    /// Returns the streams <paramref name="messageNames"/> live on: each declared stream once, and one derived stream
    /// per stream key carrying the union of the subjects its names need.
    /// </summary>
    public List<NatsStreamSpec> ResolveGroups(
        MessageLane lane,
        IReadOnlyCollection<string> messageNames,
        ISet<string> shardedMessageNames
    )
    {
        // A declared stream is ensured once whichever of its names asked; names that share a derived stream are ensured
        // together with the union of their subjects.
        var specs = new Dictionary<string, NatsStreamSpec>(StringComparer.Ordinal);
        var derivedNames = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        foreach (var name in messageNames)
        {
            if (_FindDeclared(lane, name) is { } declared)
            {
                specs.TryAdd(declared.Name, declared);
                continue;
            }

            var key = StreamKey(name);
            if (!derivedNames.TryGetValue(key, out var names))
            {
                derivedNames[key] = names = [];
            }

            names.Add(name);
        }

        foreach (var (key, names) in derivedNames)
        {
            var spec = _Derived(lane, key, BuildStreamSubjects(key, names, shardedMessageNames));
            specs.TryAdd(spec.Name, spec);
        }

        return [.. specs.Values];
    }

    private NatsStreamSpec _Derived(MessageLane lane, string streamKey, IReadOnlyList<string> logicalSubjects)
    {
        return new NatsStreamSpec(
            NatsPhysicalAddress.Stream(_options.HostPrefix, lane, streamKey),
            Owned: true,
            [.. logicalSubjects.Select(subject => NatsPhysicalAddress.Subject(_options.HostPrefix, lane, subject))],
            NatsPhysicalAddress.Retention(lane),
            MaxAge: null,
            MaxBytes: null,
            Configure: null
        );
    }

    /// <summary>Creates a missing owned stream or reconciles an existing one; checks a bound stream.</summary>
    /// <param name="js">The JetStream context.</param>
    /// <param name="lane">The lane of the messages that asked for the stream, or <see langword="null"/> for a declared one.</param>
    /// <param name="spec">The stream.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    public async Task EnsureStreamAsync(
        INatsJSContext js,
        MessageLane? lane,
        NatsStreamSpec spec,
        CancellationToken cancellationToken
    )
    {
        using var cts = _options.StreamCreateTimeout.ToCancellationTokenSource(cancellationToken);

        var live = await GetStreamAsync(js, spec.Name, cts.Token).ConfigureAwait(false);

        if (!spec.Owned)
        {
            CheckBound(lane, spec, live);
            return;
        }

        await _EnsureOwnedAsync(js, spec, live, cts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Checks, without writing, that <paramref name="live"/> is the stream <paramref name="spec"/> asks for: an owned
    /// stream exists and matches this application's configuration, and a bound one exists and carries its subjects.
    /// </summary>
    /// <exception cref="ResourceProvisioningException">The stream is missing or diverges.</exception>
    /// <exception cref="InvalidOperationException">A bound stream does not suit its lane or subjects.</exception>
    public void CheckStream(MessageLane? lane, NatsStreamSpec spec, StreamInfo? live)
    {
        if (!spec.Owned)
        {
            CheckBound(lane, spec, live);
            return;
        }

        if (live is null)
        {
            throw NatsTopologyErrors.Missing("stream", spec.Name);
        }

        var desired = _Desired(spec, live.Config.Subjects);
        var divergences = _Divergences(desired, live);

        if (divergences.Count > 0)
        {
            throw new ResourceProvisioningException(
                NatsStreamReconciliation.ComposeDivergenceMessage(
                    spec.Name,
                    divergences,
                    offerProvision: divergences.TrueForAll(static divergence => !divergence.IsImmutable)
                )
            );
        }
    }

    /// <summary>Returns the stream's info, or <see langword="null"/> when it does not exist.</summary>
    public static async Task<StreamInfo?> GetStreamAsync(
        INatsJSContext js,
        string name,
        CancellationToken cancellationToken
    )
    {
        try
        {
            return (await js.GetStreamAsync(name, cancellationToken: cancellationToken).ConfigureAwait(false)).Info;
        }
        catch (NatsJSApiException ex) when (IsStreamNotFound(ex))
        {
            return null;
        }
    }

    /// <summary>Whether JetStream reports that a stream does not exist.</summary>
    public static bool IsStreamNotFound(NatsJSApiException exception) =>
        exception.Error.Code == 404 || exception.Error.ErrCode == 10059;

    /// <summary>Checks a bound stream: it exists, carries its declared subjects, and suits a Bus consumer.</summary>
    /// <exception cref="ResourceProvisioningException">The stream does not exist.</exception>
    /// <exception cref="InvalidOperationException">The stream does not carry its subjects or suit its lane.</exception>
    public static void CheckBound(MessageLane? lane, NatsStreamSpec spec, StreamInfo? live)
    {
        // A bound stream belongs to whoever manages it outside the application: report what is wrong, never fix it.
        if (live is null)
        {
            throw new ResourceProvisioningException(
                $"NATS stream '{spec.Name}' is declared with Bind, so Headless never creates it, and it does not exist. "
                    + "Create it outside the application, or declare it with Own."
            );
        }

        var uncovered = NatsStreamReconciliation.FindUncoveredSubjects(spec.Subjects, live.Config.Subjects);

        if (uncovered.Count > 0)
        {
            throw new InvalidOperationException(
                $"NATS stream '{spec.Name}' does not carry {string.Join(", ", uncovered)}, which its Bind declaration "
                    + "names; JetStream delivers nothing to a consumer filter the stream does not carry."
            );
        }

        if (lane is MessageLane.Bus && live.Config.Retention is StreamConfigRetention.Workqueue)
        {
            throw new InvalidOperationException(
                $"NATS stream '{spec.Name}' uses work-queue retention, which refuses the separate durable consumer each "
                    + "Bus consumer group needs. Bind Bus messages to a stream with limits or interest retention."
            );
        }
    }

    private async Task _EnsureOwnedAsync(
        INatsJSContext js,
        NatsStreamSpec spec,
        StreamInfo? live,
        CancellationToken cancellationToken
    )
    {
        var desired = _Desired(spec, live?.Config.Subjects);

        if (live is null)
        {
            live = (await js.CreateStreamAsync(desired.Config, cancellationToken).ConfigureAwait(false)).Info;

            // CreateStreamAsync returns an existing same-name stream if another client won the race. Treat that
            // topology exactly like the pre-existing branch: keep its subjects and run the same reconciliation instead
            // of assuming this create won.
            if (live.Config.Subjects is { } racedSubjects)
            {
                desired.UnionSubjects(racedSubjects);
            }
        }

        var divergences = _Divergences(desired, live);

        if (divergences.Count == 0)
        {
            return;
        }

        if (divergences.TrueForAll(static divergence => !divergence.IsImmutable))
        {
            await js.UpdateStreamAsync(desired.Config, cancellationToken).ConfigureAwait(false);

            return;
        }

        // An InvalidOperationException, like the identity guard: a configuration fault the deploy step reports as is.
        throw new InvalidOperationException(
            NatsStreamReconciliation.ComposeDivergenceMessage(spec.Name, divergences, offerProvision: false)
        );
    }

    // The configuration this application wants for an owned stream, keeping the subjects the live stream already carries.
    private DesiredStream _Desired(NatsStreamSpec spec, IEnumerable<string>? liveSubjects)
    {
        // Several hosts can contribute subjects to one derived stream, and an update REPLACES the subject list, so
        // union with whatever the stream already carries (from another host, or a pre-provisioned stream) to avoid
        // clobbering it.
        var subjects = new HashSet<string>(spec.Subjects, StringComparer.Ordinal);

        if (liveSubjects is not null)
        {
            subjects.UnionWith(liveSubjects);
        }

        // JetStream rejects a stream whose subject list contains overlapping entries, so drop any exact subject already
        // covered by a '.>' wildcard in the union (e.g. a pre-provisioned 'prefix.>' catch-all subsumes 'prefix.foo').
        var expectedSubjects = NatsConsumerClient.PruneOverlappingSubjects(subjects);
        var retention = spec.Retention ?? StreamConfigRetention.Limits;

        var config = new StreamConfig
        {
            Name = spec.Name,
            Subjects = [.. expectedSubjects],
            NoAck = false,
            // File storage is the production default. Override via StreamOptions
            // for dev/testing: config.Storage = StreamConfigStorage.Memory;
            Storage = StreamConfigStorage.File,
            Retention = retention,
        };

        // NATS's defaults keep a stream's messages without limit, so every owned stream gets an age limit unless the
        // application opts out with TimeSpan.Zero.
        var maxAge = spec.MaxAge ?? _options.DefaultStreamMaxAge;

        if (maxAge > TimeSpan.Zero)
        {
            config.MaxAge = maxAge;
        }

        if (spec.MaxBytes is { } maxBytes)
        {
            config.MaxBytes = maxBytes;
        }

        config.DuplicateWindow = _DuplicateWindow(spec, maxAge);

        // Snapshot either side of the callbacks so the comparison can tell a field the operator asserted from one the
        // server will fill with its own default. Diffing an unasserted field would report drift against every stream
        // that exists.
        var beforeCallbacks = NatsStreamReconciliation.Snapshot(config);
        spec.Configure?.Invoke(config);
        _options.StreamOptions?.Invoke(config);
        var assertedFields = NatsStreamReconciliation.AssertedFields(
            beforeCallbacks,
            NatsStreamReconciliation.Snapshot(config)
        );

        // The provider sets these itself, so they are asserted whether or not a callback touched them.
        assertedFields.Add(nameof(StreamConfig.Storage));
        assertedFields.Add(nameof(StreamConfig.NoAck));
        assertedFields.Add(nameof(StreamConfig.Retention));
        assertedFields.Add(nameof(StreamConfig.DuplicateWindow));

        if (maxAge > TimeSpan.Zero)
        {
            assertedFields.Add(nameof(StreamConfig.MaxAge));
        }

        if (spec.MaxBytes is not null)
        {
            assertedFields.Add(nameof(StreamConfig.MaxBytes));
        }

        if (
            !string.Equals(config.Name, spec.Name, StringComparison.Ordinal)
            || config.Retention != retention
            || config.Subjects?.ToHashSet(StringComparer.Ordinal).SetEquals(expectedSubjects) != true
        )
        {
            throw new InvalidOperationException(
                $"NATS stream '{spec.Name}' identity, subjects, and retention are fixed by its declaration or its lane. "
                    + "StreamOptions and Configure may set storage, replicas, and limits but cannot change them."
            );
        }

        return new DesiredStream(config, assertedFields, subjects, expectedSubjects);
    }

    private static List<StreamDivergence> _Divergences(DesiredStream desired, StreamInfo live)
    {
        var divergences = new List<StreamDivergence>(
            NatsStreamReconciliation.CompareFields(desired.Config, live.Config, desired.AssertedFields)
        );

        // A subject this host needs that the stream does not carry is not cosmetic drift: JetStream delivers nothing,
        // and reports no error, to a consumer filter that matches no subject.
        var uncovered = NatsStreamReconciliation.FindUncoveredSubjects(desired.ExpectedSubjects, live.Config.Subjects);

        if (uncovered.Count > 0)
        {
            divergences.Add(
                new StreamDivergence(
                    nameof(StreamConfig.Subjects),
                    string.Join(", ", uncovered),
                    "not carried by the stream",
                    IsImmutable: false
                )
            );
        }

        return divergences;
    }

    // JetStream refuses a duplicate window longer than the stream's age limit. A declared window is the application's
    // explicit choice, so it fails loudly; the default window only shrinks to fit a short-lived stream.
    private TimeSpan _DuplicateWindow(NatsStreamSpec spec, TimeSpan maxAge)
    {
        if (spec.DuplicateWindow is { } declared)
        {
            if (maxAge > TimeSpan.Zero && declared > maxAge)
            {
                throw new InvalidOperationException(
                    $"NATS stream '{spec.Name}' duplicate window ({declared}) exceeds its MaxAge ({maxAge}); JetStream refuses it."
                );
            }

            return declared;
        }

        var window = _options.DefaultDuplicateWindow;

        return maxAge > TimeSpan.Zero && window > maxAge ? maxAge : window;
    }

    /// <summary>The configuration this application wants for one owned stream, and the fields it asserts.</summary>
    private sealed class DesiredStream(
        StreamConfig config,
        HashSet<string> assertedFields,
        HashSet<string> subjects,
        List<string> expectedSubjects
    )
    {
        public StreamConfig Config { get; } = config;

        public HashSet<string> AssertedFields { get; } = assertedFields;

        public List<string> ExpectedSubjects { get; private set; } = expectedSubjects;

        public void UnionSubjects(IEnumerable<string> more)
        {
            subjects.UnionWith(more);
            ExpectedSubjects = NatsConsumerClient.PruneOverlappingSubjects(subjects);
            Config.Subjects = [.. ExpectedSubjects];
        }
    }
}
