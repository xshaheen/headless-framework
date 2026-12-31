// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.RegularExpressions;
using Headless.Checks;
using Headless.Logging.Internal;
using Microsoft.Extensions.Compliance.Classification;
using Microsoft.Extensions.Compliance.Redaction;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Logging;

/// <summary>Configures redaction inside <c>AddHeadlessRedaction(setup =&gt; …)</c>.</summary>
/// <remarks>
/// Each call to <c>AddHeadlessRedaction</c> applies only what its own builder asked for, so an app and the libraries it
/// uses can each call it in any order: a library's bare call never undoes the app's <see cref="UseHmac(IConfigurationSection)"/>
/// or its text patterns.
/// </remarks>
public sealed class HeadlessRedactionSetupBuilder
{
    internal HeadlessRedactionSetupBuilder(IServiceCollection services)
    {
        Services = Argument.IsNotNull(services);
    }

    internal IServiceCollection Services { get; }

    internal List<Action<IRedactionBuilder>> RedactionActions { get; } = [];

    /// <summary>
    /// Replaces <see cref="PrivateDataAttribute"/> and <see cref="IdentifierDataAttribute"/> values with an HMAC
    /// pseudonym instead of erasing them, keyed from <paramref name="hmacSection"/>.
    /// </summary>
    /// <remarks>
    /// The same value always yields the same pseudonym under one key, so operators can tell that two events concern the
    /// same person or id; the pseudonym cannot be reversed without the key. Rotating the key breaks that correlation
    /// across the rotation. The section binds <see cref="HmacRedactorOptions"/>: a Base64 <c>Key</c> of at least 44
    /// characters and a <c>KeyId</c> appended to each pseudonym. Keep the key in a secret store.
    /// <see cref="SecretDataAttribute"/> values are erased even with a key.
    /// </remarks>
    /// <param name="hmacSection">The configuration section that binds <see cref="HmacRedactorOptions"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="hmacSection"/> is <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder UseHmac(IConfigurationSection hmacSection)
    {
        Argument.IsNotNull(hmacSection);

        RedactionActions.Add(redaction => redaction.SetHmacRedactor(hmacSection, _Pseudonymized));

        return this;
    }

    /// <summary>
    /// Replaces <see cref="PrivateDataAttribute"/> and <see cref="IdentifierDataAttribute"/> values with an HMAC
    /// pseudonym instead of erasing them, keyed by <paramref name="configureHmac"/>.
    /// </summary>
    /// <remarks>
    /// The same value always yields the same pseudonym under one key; rotating the key breaks that correlation across
    /// the rotation. <see cref="HmacRedactorOptions.Key"/> is a Base64 key of at least 44 characters; keep it in a
    /// secret store. <see cref="SecretDataAttribute"/> values are erased even with a key.
    /// </remarks>
    /// <param name="configureHmac">Sets the HMAC key and key id.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configureHmac"/> is <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder UseHmac(Action<HmacRedactorOptions> configureHmac)
    {
        Argument.IsNotNull(configureHmac);

        RedactionActions.Add(redaction => redaction.SetHmacRedactor(configureHmac, _Pseudonymized));

        return this;
    }

    /// <summary>
    /// Changes Microsoft's redaction directly: map your own classifications to redactors, or replace a Headless
    /// default.
    /// </summary>
    /// <param name="configure">Runs after the Headless defaults.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="configure"/> is <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder ConfigureRedaction(Action<IRedactionBuilder> configure)
    {
        Argument.IsNotNull(configure);

        RedactionActions.Add(configure);

        return this;
    }

    /// <summary>
    /// Redacts a structured log property by its name, as if its value carried <paramref name="classification"/>: for a
    /// value logged through a plain <c>{Email}</c> hole, or by a library, where no attribute can reach it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The name is matched ignoring case, in every log entry, scope, and <see cref="Exception.Data"/> entry (with a
    /// string key) on a logged exception. The value goes through the classification's redactor, so it is erased, or
    /// becomes an HMAC pseudonym under <see cref="UseHmac(IConfigurationSection)"/>, exactly as a <c>[PrivateData]</c>
    /// member would; a collection is redacted element by element. The rendered message carries the redacted value in
    /// place of the raw one. The same name is redacted in enrichment values, span tags (on a tracer with
    /// <c>AddHeadlessTextRedaction</c>), and is dropped from propagated baggage.
    /// </para>
    /// <para>
    /// A value printed with a format that changes its text, such as <c>{Amount:N2}</c>, is redacted in the property but
    /// can keep its formatted text in the message: classify such a value, or add a <c>MaskText</c> pattern. Members of a
    /// logged object are not matched by name: mark each member with its classification attribute, which redacts it
    /// wherever the object is logged.
    /// </para>
    /// </remarks>
    /// <param name="name">The property name as it appears in message templates, for example <c>"Email"</c>.</param>
    /// <param name="classification">The classification to redact the value as, such as <see cref="HeadlessDataClassifications.Private"/>.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="name"/> is <see langword="null"/> or empty.</exception>
    public HeadlessRedactionSetupBuilder ClassifyProperty(string name, DataClassification classification)
    {
        Argument.IsNotNullOrEmpty(name);

        Services.AddSingleton(new LogPropertyClassification(name, classification));

        return this;
    }

    /// <summary>
    /// Masks every match of <paramref name="pattern"/> in the text of log entries: the rendered message, property
    /// values, scope values and rendered scope text, and the messages and <see cref="Exception.Data"/> values of a
    /// logged exception. For value shapes no classification reaches.
    /// </summary>
    /// <remarks>
    /// The pattern is compiled culture-invariant with a 200 ms match timeout. A timed-out match replaces the whole
    /// text, so a slow match never lets the value through. A logged exception whose message, <see cref="Exception.Data"/>
    /// value, or inner exception matches reaches providers as a masked copy of the same type.
    /// </remarks>
    /// <param name="pattern">The shape to mask, for example <c>@"\b\d{14}\b"</c>.</param>
    /// <param name="replacement">The text that replaces each match.</param>
    /// <param name="scope">Limits the categories and levels the pattern scans; every entry when omitted.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException"><paramref name="pattern"/> is <see langword="null"/> or empty.</exception>
    public HeadlessRedactionSetupBuilder MaskText(
        string pattern,
        string replacement = "***",
        Action<LogTextRedactionScope>? scope = null
    )
    {
        Argument.IsNotNullOrEmpty(pattern);

        // regex-timeout: the application supplies the pattern, which may backtrack without bound, and it runs on every log
        // entry. A text that times out is masked whole, so a busy machine costs a readable entry and never leaks a value.
        var regex = new Regex(
            pattern,
            RegexOptions.CultureInvariant | RegexOptions.Compiled,
            RegexPatterns.MatchTimeout
        );

        return MaskText(regex, replacement, scope);
    }

    /// <summary>
    /// Masks every match of <paramref name="pattern"/> in the text of log entries: the rendered message, property
    /// values, scope values and rendered scope text, and the messages and <see cref="Exception.Data"/> values of a
    /// logged exception. For value shapes no classification reaches.
    /// </summary>
    /// <remarks>
    /// Give the pattern a match timeout, because it runs on every scanned entry: a timed-out match replaces the whole
    /// text. A logged exception whose message, <see cref="Exception.Data"/> value, or inner exception matches reaches
    /// providers as a masked copy of the same type.
    /// </remarks>
    /// <param name="pattern">The shape to mask.</param>
    /// <param name="replacement">The text that replaces each match.</param>
    /// <param name="scope">Limits the categories and levels the pattern scans; every entry when omitted.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="pattern"/> is <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder MaskText(
        Regex pattern,
        string replacement = "***",
        Action<LogTextRedactionScope>? scope = null
    )
    {
        Argument.IsNotNull(pattern);
        Argument.IsNotNull(replacement);

        return MaskText(new RegexLogTextRedactor(pattern, replacement), scope);
    }

    /// <summary>Masks log text with a redactor of your own.</summary>
    /// <param name="redactor">The redactor.</param>
    /// <param name="scope">Limits the categories and levels the redactor scans; every entry when omitted.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="redactor"/> is <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder MaskText(
        ILogTextRedactor redactor,
        Action<LogTextRedactionScope>? scope = null
    )
    {
        Argument.IsNotNull(redactor);

        var options = new LogTextRedactionScope();
        scope?.Invoke(options);

        Services.AddSingleton(new LogTextRedactorRegistration(redactor, options.MinimumLevel, [.. options.Categories]));

        return this;
    }

    /// <summary>
    /// Masks log text with a group of scanners that all read the original text: overlapping matches are merged and
    /// replaced once, so no part of a value stays visible because another match was masked first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Use it when shapes can overlap. Separate <c>MaskText</c> calls run one after another, each on the previous
    /// result, so masking <c>ABCD</c> in <c>ABCDEF</c> hides a match of <c>CDEF</c> and leaves <c>EF</c>. The group is
    /// one step in that sequence, and only the scanners inside it are merged.
    /// </para>
    /// <para>
    /// Ranges that touch without overlapping are replaced separately. <paramref name="replacement"/> is literal text:
    /// <c>$1</c> is not a substitution. A timed-out pattern replaces the whole text with
    /// <paramref name="replacement"/>; any other scanner failure, a range outside the text included, replaces it with a
    /// placeholder that names the exception type.
    /// </para>
    /// </remarks>
    /// <param name="scanners">The scanners, in any order. Use <see cref="RegexLogTextScanner"/> for a pattern.</param>
    /// <param name="replacement">The text that replaces each merged range.</param>
    /// <param name="scope">Limits the categories and levels the group scans; every entry when omitted.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="scanners"/> or <paramref name="replacement"/> is <see langword="null"/>.
    /// </exception>
    /// <exception cref="ArgumentException"><paramref name="scanners"/> is empty or holds a <see langword="null"/>.</exception>
    public HeadlessRedactionSetupBuilder MaskText(
        IEnumerable<ILogTextScanner> scanners,
        string replacement = "***",
        Action<LogTextRedactionScope>? scope = null
    )
    {
        Argument.IsNotNull(scanners);
        Argument.IsNotNull(replacement);

        ILogTextScanner[] group = [.. scanners];
        Argument.IsNotNullOrEmpty(group, paramName: nameof(scanners));
        Argument.HasNoNulls(group, paramName: nameof(scanners));

        return MaskText(new MergingLogTextRedactor(group, replacement), scope);
    }

    // Private data and identifiers are what operators correlate on, so they are the classifications an HMAC key
    // pseudonymizes; a secret is never correlated on, so it is always erased.
    private static readonly DataClassificationSet[] _Pseudonymized =
    [
        new(HeadlessDataClassifications.Private),
        new(HeadlessDataClassifications.Identifier),
    ];
}
