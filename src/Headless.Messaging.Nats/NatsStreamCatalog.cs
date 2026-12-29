// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using NATS.Client.JetStream.Models;

namespace Headless.Messaging.Nats;

/// <summary>
/// The JetStream streams an application declares by name, each owned by Headless or bound to a stream managed
/// elsewhere. A message lives on the declared stream whose subjects cover its subject; a message no declared stream
/// covers gets a stream Headless derives from its name.
/// </summary>
/// <remarks>
/// Declare a stream when its name, subjects, or limits matter to operators, or when it is provisioned outside the
/// application (the NATS CLI, Terraform, the NACK Kubernetes controller) and Headless must never change it.
/// </remarks>
public sealed class NatsStreamCatalog
{
    // nats-server rejects stream names longer than JSMaxNameLen (255 bytes) or containing whitespace, control chars,
    // '.', '*', '>', '/', or '\' (they become file names and subject tokens), and Headless reserves the names it derives.
    private const int _MaxStreamNameBytes = 255;
    private static readonly char[] _InvalidNameCharacters = ['.', '*', '>', '/', '\\'];

    // Subject spaces Headless or the server owns: replies, JetStream's API, system events, and inboxes.
    private static readonly string[] _ReservedSubjects = ["headless.reply.>", "$JS.>", "$SYS.>", "_INBOX.>"];

    private readonly List<NatsStreamSpec> _streams = [];

    internal IReadOnlyList<NatsStreamSpec> Streams => _streams;

    /// <summary>
    /// Declares a stream Headless creates and keeps in shape when <c>resources provision</c> runs.
    /// It defaults to limits retention, which suits both lanes, bounded by
    /// <see cref="NatsMessagingOptions.DefaultStreamMaxAge"/>.
    /// </summary>
    /// <param name="name">The JetStream stream name.</param>
    /// <param name="configure">Sets the subjects the stream carries (required) and optionally its retention and limits.</param>
    /// <returns>The same catalog for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// The name is invalid, already declared, or reserved, or the stream declares no subject or a reserved one.
    /// </exception>
    public NatsStreamCatalog Own(string name, Action<NatsStreamBuilder> configure)
    {
        Argument.IsNotNull(configure);
        _ValidateName(name);

        var builder = new NatsStreamBuilder();
        configure(builder);
        _ValidateSubjects(name, builder.StreamSubjects);

        if (
            builder is { StreamDuplicateWindow: { } window, StreamMaxAge: { } maxAge }
            && maxAge > TimeSpan.Zero
            && window > maxAge
        )
        {
            throw new ArgumentException(
                $"NATS stream '{name}' duplicate window ({window}) exceeds its MaxAge ({maxAge}); JetStream refuses it.",
                nameof(configure)
            );
        }

        _streams.Add(
            new NatsStreamSpec(
                name,
                Owned: true,
                [.. builder.StreamSubjects],
                builder.StreamRetention ?? StreamConfigRetention.Limits,
                builder.StreamMaxAge,
                builder.StreamMaxBytes,
                builder.ConfigureStream,
                builder.StreamDuplicateWindow
            )
        );
        return this;
    }

    /// <summary>
    /// Declares a stream managed outside the application. Headless never creates, updates, or deletes it; it checks
    /// that the stream exists and carries the subjects of the messages that use it.
    /// </summary>
    /// <param name="name">The JetStream stream name.</param>
    /// <param name="subjects">The subjects the stream carries, so Headless knows which messages live on it.</param>
    /// <returns>The same catalog for chaining.</returns>
    /// <exception cref="ArgumentException">
    /// The name is invalid, already declared, or reserved, or no subject or a reserved one is given.
    /// </exception>
    public NatsStreamCatalog Bind(string name, params string[] subjects)
    {
        Argument.IsNotNull(subjects);
        _ValidateName(name);
        _ValidateSubjects(name, subjects);

        _streams.Add(
            new NatsStreamSpec(
                name,
                Owned: false,
                [.. subjects],
                Retention: null,
                MaxAge: null,
                MaxBytes: null,
                Configure: null
            )
        );
        return this;
    }

    // Declarations are validated as written; applying a host prefix rewrites owned stream names and 'headless.' subjects,
    // which can collide with a bound stream's name or subjects, so the rewritten catalog is re-validated before mutating.
    internal void ApplyHostPrefix(string hostPrefix)
    {
        if (hostPrefix.Length == 0)
        {
            return;
        }

        var rewritten = new List<NatsStreamSpec>(_streams.Count);
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var spec in _streams)
        {
            var newName = spec.Owned ? NatsPhysicalAddress.OwnedDeclaredStream(hostPrefix, spec.Name) : spec.Name;

            if (Encoding.UTF8.GetByteCount(newName) > _MaxStreamNameBytes)
            {
                throw new InvalidOperationException(
                    $"NATS stream '{spec.Name}' with host prefix '{hostPrefix}' becomes '{newName}', which exceeds the {_MaxStreamNameBytes}-byte NATS limit."
                );
            }

            if (!names.Add(newName))
            {
                throw new InvalidOperationException(
                    $"NATS stream '{newName}' collides with another declared stream after applying host prefix '{hostPrefix}'."
                );
            }

            string[] newSubjects =
            [
                .. spec.Subjects.Select(subject => NatsPhysicalAddress.DeclaredSubject(hostPrefix, subject)),
            ];

            for (var i = 0; i < newSubjects.Length; i++)
            {
                for (var j = i + 1; j < newSubjects.Length; j++)
                {
                    if (NatsStreamReconciliation.Overlaps(newSubjects[i], newSubjects[j]))
                    {
                        throw new InvalidOperationException(
                            $"NATS stream '{newName}' has overlapping subjects '{newSubjects[i]}' and '{newSubjects[j]}' after applying host prefix '{hostPrefix}'."
                        );
                    }
                }

                var overlapping = rewritten.Find(other =>
                    other.Subjects.Any(otherSubject => NatsStreamReconciliation.Overlaps(otherSubject, newSubjects[i]))
                );
                if (overlapping is not null)
                {
                    throw new InvalidOperationException(
                        $"NATS stream '{newName}' subject '{newSubjects[i]}' overlaps stream '{overlapping.Name}' after applying host prefix '{hostPrefix}'."
                    );
                }
            }

            rewritten.Add(spec with { Name = newName, Subjects = newSubjects });
        }

        _streams.Clear();
        _streams.AddRange(rewritten);
    }

    private void _ValidateName(string name)
    {
        Argument.IsNotNullOrWhiteSpace(name);

        if (
            name.IndexOfAny(_InvalidNameCharacters) >= 0
            || name.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))
        )
        {
            throw new ArgumentException(
                $"NATS stream name '{name}' cannot contain whitespace, control characters, '.', '*', '>', '/', or '\\'.",
                nameof(name)
            );
        }

        if (Encoding.UTF8.GetByteCount(name) > _MaxStreamNameBytes)
        {
            throw new ArgumentException(
                $"NATS stream name '{name}' exceeds the {_MaxStreamNameBytes}-byte NATS limit.",
                nameof(name)
            );
        }

        if (name.StartsWith("headless-", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"NATS stream name '{name}' is reserved: Headless derives the 'headless-' names itself.",
                nameof(name)
            );
        }

        if (_streams.Exists(stream => string.Equals(stream.Name, name, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"NATS stream '{name}' is already declared.", nameof(name));
        }
    }

    private void _ValidateSubjects(string name, IReadOnlyCollection<string> subjects)
    {
        if (subjects.Count == 0)
        {
            throw new ArgumentException($"NATS stream '{name}' must declare at least one subject.", nameof(subjects));
        }

        var accepted = new List<string>(subjects.Count);

        foreach (var subject in subjects)
        {
            if (NatsExternalSubjectRules.FilterError(subject) is { } error)
            {
                throw new ArgumentException(
                    $"NATS stream '{name}' has an invalid subject '{subject}': {error}.",
                    nameof(subjects)
                );
            }

            if (_ReservedSubjects.Any(reserved => NatsStreamReconciliation.Overlaps(reserved, subject)))
            {
                throw new ArgumentException(
                    $"NATS stream '{name}' subject '{subject}' overlaps a reserved subject space ({string.Join(", ", _ReservedSubjects)}).",
                    nameof(subjects)
                );
            }

            var intraOverlap = accepted.Find(other => NatsStreamReconciliation.Overlaps(other, subject));
            if (intraOverlap is not null)
            {
                throw new ArgumentException(
                    $"NATS stream '{name}' has overlapping subjects '{intraOverlap}' and '{subject}'.",
                    nameof(subjects)
                );
            }

            // JetStream refuses a second stream whose subjects overlap an existing one, so two declarations that
            // overlap could never both exist, and a message could not tell which one it lives on.
            var overlapping = _streams.Find(stream =>
                stream.Subjects.Any(other => NatsStreamReconciliation.Overlaps(other, subject))
            );
            if (overlapping is not null)
            {
                throw new ArgumentException(
                    $"NATS stream '{name}' subject '{subject}' overlaps stream '{overlapping.Name}'.",
                    nameof(subjects)
                );
            }

            accepted.Add(subject);
        }
    }
}

/// <summary>Configures a stream declared with <see cref="NatsStreamCatalog.Own"/>.</summary>
public sealed class NatsStreamBuilder
{
    private readonly List<string> _subjects = [];

    internal IReadOnlyCollection<string> StreamSubjects => _subjects;

    internal StreamConfigRetention? StreamRetention { get; private set; }

    internal TimeSpan? StreamMaxAge { get; private set; }

    internal long? StreamMaxBytes { get; private set; }

    internal TimeSpan? StreamDuplicateWindow { get; private set; }

    internal Action<StreamConfig>? ConfigureStream { get; private set; }

    /// <summary>Adds subjects the stream carries; NATS wildcards (<c>*</c>, <c>&gt;</c>) are allowed.</summary>
    /// <param name="subjects">The subjects, such as <c>headless.queue.orders.&gt;</c>.</param>
    /// <returns>The same builder for chaining.</returns>
    public NatsStreamBuilder Subjects(params string[] subjects)
    {
        Argument.IsNotNull(subjects);
        _subjects.AddRange(subjects);
        return this;
    }

    /// <summary>Sets the retention policy. Defaults to <see cref="StreamConfigRetention.Limits"/>.</summary>
    /// <param name="retention">The retention policy.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <remarks>
    /// <see cref="StreamConfigRetention.Workqueue"/> refuses the several durable consumers the Bus lane creates, and
    /// <see cref="StreamConfigRetention.Interest"/> discards a message no consumer exists for yet.
    /// </remarks>
    public NatsStreamBuilder Retention(StreamConfigRetention retention)
    {
        StreamRetention = retention;
        return this;
    }

    /// <summary>Sets how long the stream keeps a message. Defaults to <see cref="NatsMessagingOptions.DefaultStreamMaxAge"/>.</summary>
    /// <param name="maxAge">The maximum message age; <see cref="TimeSpan.Zero"/> keeps messages without an age limit.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxAge"/> is negative.</exception>
    public NatsStreamBuilder MaxAge(TimeSpan maxAge)
    {
        StreamMaxAge = Argument.IsPositiveOrZero(maxAge);
        return this;
    }

    /// <summary>Sets the most bytes the stream stores before discarding its oldest messages.</summary>
    /// <param name="maxBytes">The byte limit.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxBytes"/> is not positive.</exception>
    public NatsStreamBuilder MaxBytes(long maxBytes)
    {
        StreamMaxBytes = Argument.IsPositive(maxBytes);
        return this;
    }

    /// <summary>
    /// Sets how long the stream remembers a published message ID to drop a repeated publish of it. Defaults to
    /// <see cref="NatsMessagingOptions.DefaultDuplicateWindow"/>.
    /// </summary>
    /// <param name="duplicateWindow">The window; it may not exceed the stream's <c>MaxAge</c>.</param>
    /// <returns>The same builder for chaining.</returns>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="duplicateWindow"/> is not positive.</exception>
    public NatsStreamBuilder DuplicateWindow(TimeSpan duplicateWindow)
    {
        StreamDuplicateWindow = Argument.IsPositive(duplicateWindow);
        return this;
    }

    /// <summary>
    /// Adjusts any other stream setting (storage, replicas, discard policy). The name, subjects, and retention stay as
    /// declared.
    /// </summary>
    /// <param name="configure">The callback, run after the declared settings and before <see cref="NatsMessagingOptions.StreamOptions"/>.</param>
    /// <returns>The same builder for chaining.</returns>
    public NatsStreamBuilder Configure(Action<StreamConfig> configure)
    {
        ConfigureStream = Argument.IsNotNull(configure);
        return this;
    }
}

/// <summary>One stream the provisioner ensures or checks: declared in the catalog, or derived from a message name.</summary>
internal sealed record NatsStreamSpec(
    string Name,
    bool Owned,
    IReadOnlyList<string> Subjects,
    StreamConfigRetention? Retention,
    TimeSpan? MaxAge,
    long? MaxBytes,
    Action<StreamConfig>? Configure,
    TimeSpan? DuplicateWindow = null
);
