// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;

namespace Headless.Idempotency;

/// <summary>
/// The admission a request reached its handler under. The idempotency middleware sets it as an
/// <see cref="Microsoft.AspNetCore.Http.HttpContext" /> feature before it calls the handler, and only when the request
/// was admitted; read it with <c>HttpContext.GetHttpIdempotencyContext()</c>.
/// </summary>
/// <remarks>
/// <para>
/// A handler whose writes must commit only while it still owns the key fences them in its own unit of work with
/// <c>unit.Idempotency.FenceAsync(context.Admission)</c>. The middleware completes the admission with the captured
/// response after the handler returns, so a crash between the handler's commit and that completion re-runs the
/// handler on the next retry with <see cref="IsTakeover" /> set.
/// </para>
/// <para>
/// A handler closes that window by recording a recovery point in the same unit as its last writes:
/// <c>unit.Idempotency.SetRecoveryPointAsync(context.Admission, "done", resultState, contract)</c>. The retry that
/// takes the key over reads it from <see cref="RecoveryPoint" /> and rebuilds its response from that state instead of
/// running the work again. A multi-step handler records one point per step the same way and resumes after the last.
/// </para>
/// <para>
/// Call <see cref="AddTag" /> or <see cref="AddTags" /> while handling the request to associate subject or resource
/// identifiers with the settled response so it can later be scrubbed by tag without scanning stored payloads. Tags
/// attached here are persisted before the middleware settles the captured response, and are discarded if the response
/// is not cached or the handler throws.
/// </para>
/// </remarks>
[PublicAPI]
public interface IHttpIdempotencyContext
{
    /// <summary>Gets the raw <c>Idempotency-Key</c> header value the client sent.</summary>
    string HeaderKey { get; }

    /// <summary>
    /// Gets the scope string the key was derived from: the <see cref="HttpIdempotencyOptions.KeyDeriver" /> output, or the
    /// default composition of user, method, path, query, and header key.
    /// </summary>
    string Scope { get; }

    /// <summary>
    /// Gets the idempotency key the durable store admitted: the lowercase SHA-256 hex of <see cref="Scope" />. The
    /// store scopes it by the authenticated principal's tenant claim (the host scope when there is none), recorded on
    /// <see cref="Admission" />.
    /// </summary>
    string Key { get; }

    /// <summary>Gets the admission the request holds.</summary>
    IdempotentAdmission Admission { get; }

    /// <summary>
    /// Gets the admitted attempt's generation, the fencing token the admission holds on its record while the handler
    /// runs. A later attempt of the same key always holds a higher one.
    /// </summary>
    long Generation { get; }

    /// <summary>
    /// Gets whether an earlier attempt with this key was admitted and ended without completing (it crashed or stalled
    /// past its lease). Its partial side effects may exist, so a handler that is not naturally idempotent should
    /// check before redoing them.
    /// </summary>
    bool IsTakeover { get; }

    /// <summary>
    /// Gets the last recovery point an earlier attempt with this key recorded before it ended without completing, or
    /// <see langword="null" /> when none did. The same value as <c>Admission.RecoveryPoint</c>.
    /// </summary>
    IdempotentRecoveryPoint? RecoveryPoint { get; }

    /// <summary>Gets the distinct tags attached to this request context so far.</summary>
    IReadOnlyList<string> Tags { get; }

    /// <summary>
    /// Attaches a tag (such as a subject or resource identifier) to be stored with the settled response when the
    /// middleware completes the admission. Duplicate tags are ignored.
    /// </summary>
    /// <param name="tag">The tag to associate with the settled response.</param>
    /// <exception cref="ArgumentException"><paramref name="tag" /> is blank, not a portable key, or exceeds the tag limits.</exception>
    void AddTag(string tag);

    /// <summary>
    /// Attaches one or more tags to be stored with the settled response when the middleware completes the admission.
    /// Duplicate tags are ignored.
    /// </summary>
    /// <param name="tags">The tags to associate with the settled response.</param>
    /// <exception cref="ArgumentNullException"><paramref name="tags" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">Any tag is blank, not a portable key, or exceeds the tag limits.</exception>
    void AddTags(IEnumerable<string> tags);
}

internal sealed class HttpIdempotencyContext(string headerKey, string scope, string key, IdempotentAdmission admission)
    : IHttpIdempotencyContext
{
    private readonly Lock _tagsGate = new();
    private HashSet<string>? _tagSet;
    private List<string>? _tags;

    public string HeaderKey { get; } = headerKey;

    public string Scope { get; } = scope;

    public string Key { get; } = key;

    public IdempotentAdmission Admission { get; } = admission;

    public long Generation { get; } = admission.Generation!.Value;

    public bool IsTakeover => Admission.IsTakeover;

    public IdempotentRecoveryPoint? RecoveryPoint => Admission.RecoveryPoint;

    public IReadOnlyList<string> Tags
    {
        get
        {
            lock (_tagsGate)
            {
                return _tags is { Count: > 0 } ? [.. _tags] : [];
            }
        }
    }

    public void AddTag(string tag)
    {
        _ValidateTag(tag, nameof(tag));

        lock (_tagsGate)
        {
            _AddValidatedTag(tag, nameof(tag));
        }
    }

    public void AddTags(IEnumerable<string> tags)
    {
        Argument.IsNotNull(tags);

        var validated = new List<string>();

        foreach (var tag in tags)
        {
            _ValidateTag(tag, nameof(tags));
            validated.Add(tag);
        }

        if (validated.Count == 0)
        {
            return;
        }

        lock (_tagsGate)
        {
            foreach (var tag in validated)
            {
                _AddValidatedTag(tag, nameof(tags));
            }
        }
    }

    private static void _ValidateTag(string tag, string paramName)
    {
        IdempotencyTagValidation.ValidateTag(tag, paramName);
    }

    private void _AddValidatedTag(string tag, string paramName)
    {
        _tagSet ??= new HashSet<string>(StringComparer.Ordinal);
        _tags ??= [];

        if (_tagSet.Contains(tag))
        {
            return;
        }

        if (_tagSet.Count >= IdempotencyTagValidation.MaxTagsPerCall)
        {
            throw new ArgumentException(
                $"At most {IdempotencyTagValidation.MaxTagsPerCall} distinct tags may be attached to an idempotent HTTP request.",
                paramName
            );
        }

        _tagSet.Add(tag);
        _tags.Add(tag);
    }
}
