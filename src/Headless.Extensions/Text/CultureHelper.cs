// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using Headless.Checks;

namespace Headless;

/// <summary>Helpers for inspecting and temporarily overriding the current thread's culture.</summary>
public static class CultureHelper
{
    /// <summary>Gets a value indicating whether the current UI culture is a right-to-left language.</summary>
    public static bool IsRtl => CultureInfo.CurrentUICulture.TextInfo.IsRightToLeft;

    /// <summary>
    /// Temporarily sets the current culture (and optionally the current UI culture) for the calling flow,
    /// restoring the previous cultures when the returned scope is disposed.
    /// </summary>
    /// <param name="culture">The culture name (for example <c>"en-US"</c>) to apply as the current culture.</param>
    /// <param name="uiCulture">
    /// The culture name to apply as the current UI culture; when <see langword="null"/>, <paramref name="culture"/> is used for both.
    /// </param>
    /// <returns>An <see cref="IDisposable"/> that restores the previously effective cultures when disposed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="culture"/> is <see langword="null"/>.</exception>
    /// <exception cref="CultureNotFoundException">Thrown when <paramref name="culture"/> or <paramref name="uiCulture"/> does not name a supported culture.</exception>
    public static IDisposable Use(string culture, string? uiCulture = null)
    {
        Argument.IsNotNull(culture);

        return Use(
            culture: CultureInfo.GetCultureInfo(culture),
            uiCulture: uiCulture is null ? null : CultureInfo.GetCultureInfo(uiCulture)
        );
    }

    private static readonly AsyncLocal<CultureScope?> _CurrentScope = new();

    /// <summary>
    /// Temporarily sets the current culture (and optionally the current UI culture) for the calling flow,
    /// restoring the previous cultures when the returned scope is disposed. Disposing nested scopes out of order
    /// keeps the inner scope active and restores the outer baseline once the inner scope closes.
    /// </summary>
    /// <param name="culture">The <see cref="CultureInfo"/> to apply as the current culture.</param>
    /// <param name="uiCulture">
    /// The <see cref="CultureInfo"/> to apply as the current UI culture; when <see langword="null"/>, <paramref name="culture"/> is used for both.
    /// </param>
    /// <returns>An <see cref="IDisposable"/> that restores the previously effective cultures when disposed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="culture"/> is <see langword="null"/>.</exception>
    public static IDisposable Use(CultureInfo culture, CultureInfo? uiCulture = null)
    {
        Argument.IsNotNull(culture);
        var currentCulture = CultureInfo.CurrentCulture;
        var currentUiCulture = CultureInfo.CurrentUICulture;

        var parent = _FindOpenScope(_CurrentScope.Value);
        if (parent is not null)
        {
            _CompactClosedAncestors(parent, walkOpenAncestors: true);
        }

        var scope = new CultureScope(currentCulture, currentUiCulture, parent);
        _CurrentScope.Value = scope;

        CultureInfo.CurrentCulture = culture;
        CultureInfo.CurrentUICulture = uiCulture ?? culture;

        return scope;
    }

    private static CultureScope? _FindOpenScope(CultureScope? scope)
    {
        while (scope is { IsClosed: true })
        {
            scope = scope.State.Parent;
        }

        return scope;
    }

    private static void _CompactClosedAncestors(CultureScope scope, bool walkOpenAncestors)
    {
        CultureScope? current = scope;

        while (current is not null)
        {
            var state = current.State;

            if (state.Parent is not { IsClosed: true })
            {
                if (!walkOpenAncestors)
                {
                    return;
                }

                current = state.Parent;
                continue;
            }

            var baselineCulture = state.Culture;
            var baselineUiCulture = state.UiCulture;
            var ancestor = state.Parent;

            while (ancestor is { IsClosed: true })
            {
                var ancestorState = ancestor.State;
                baselineCulture = ancestorState.Culture;
                baselineUiCulture = ancestorState.UiCulture;
                ancestor = ancestorState.Parent;
            }

            var compacted = new CultureScopeState(baselineCulture, baselineUiCulture, ancestor);

            if (current.TryUpdateState(state, compacted))
            {
                if (!walkOpenAncestors)
                {
                    return;
                }

                current = ancestor;
            }
        }
    }

    private sealed record CultureScopeState(CultureInfo Culture, CultureInfo UiCulture, CultureScope? Parent);

    private sealed class CultureScope(CultureInfo culture, CultureInfo uiCulture, CultureScope? parent) : IDisposable
    {
        private CultureScopeState _state = new(culture, uiCulture, parent);
        private int _closed;

        public CultureScopeState State => Volatile.Read(ref _state);

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public bool TryUpdateState(CultureScopeState expected, CultureScopeState updated)
        {
            return ReferenceEquals(Interlocked.CompareExchange(ref _state, updated, expected), expected);
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            // Only the active top frame mutates the ambient thread cultures; an outer scope disposed early
            // marks itself closed so the inner scope restores its baseline when unwinding.
            if (!ReferenceEquals(_CurrentScope.Value, this))
            {
                return;
            }

            _CompactClosedAncestors(this, walkOpenAncestors: false);
            var finalState = State;
            _CurrentScope.Value = finalState.Parent;
            CultureInfo.CurrentCulture = finalState.Culture;
            CultureInfo.CurrentUICulture = finalState.UiCulture;
        }
    }

    /// <summary>
    /// Temporarily overrides the current formatting and/or UI culture when either argument is non-null and differs from
    /// the active culture. Returns <see langword="null"/> when neither culture needs to change.
    /// </summary>
    /// <param name="culture">Optional formatting culture override; leaves <see cref="CultureInfo.CurrentCulture"/> unchanged when <see langword="null"/>.</param>
    /// <param name="uiCulture">Optional UI culture override; leaves <see cref="CultureInfo.CurrentUICulture"/> unchanged when <see langword="null"/>.</param>
    /// <returns>An <see cref="IDisposable"/> scope to dispose after the work completes, or <see langword="null"/> when no change was needed.</returns>
    public static IDisposable? UseOverrides(CultureInfo? culture, CultureInfo? uiCulture = null)
    {
        if (culture is null && uiCulture is null)
        {
            return null;
        }

        var targetCulture = culture ?? CultureInfo.CurrentCulture;
        var targetUICulture = uiCulture ?? CultureInfo.CurrentUICulture;

        if (
            ReferenceEquals(CultureInfo.CurrentCulture, targetCulture)
            && ReferenceEquals(CultureInfo.CurrentUICulture, targetUICulture)
        )
        {
            return null;
        }

        return Use(targetCulture, targetUICulture);
    }

    /// <summary>
    /// Resolves formatting and UI culture tags from optional explicit overrides and optional ambient capture.
    /// Setting <paramref name="explicitCulture"/> without <paramref name="explicitUICulture"/> applies it to both;
    /// setting <paramref name="explicitUICulture"/> alone still captures the ambient formatting culture when
    /// <paramref name="captureAmbient"/> is <see langword="true"/>.
    /// </summary>
    /// <param name="explicitCulture">Optional caller-supplied formatting culture tag.</param>
    /// <param name="explicitUICulture">Optional caller-supplied UI culture tag.</param>
    /// <param name="captureAmbient">
    /// When <see langword="true"/>, captures ambient thread cultures for unspecified slots. An ambient culture that
    /// <see cref="TryGetCultureInfo"/> would refuse, such as the invariant culture, is left out rather than reported.
    /// </param>
    /// <param name="maxLength">Maximum accepted length of a resolved or captured culture tag.</param>
    /// <param name="resolvedCulture">Normalized formatting culture tag, or <see langword="null"/> when none applies.</param>
    /// <param name="resolvedUICulture">Normalized UI culture tag, or <see langword="null"/> when none applies.</param>
    /// <param name="invalidTag">When returning <see langword="false"/>, the rejected caller-supplied tag.</param>
    /// <param name="invalidIsUICulture">When returning <see langword="false"/>, <see langword="true"/> if <paramref name="explicitUICulture"/> failed validation; otherwise <see langword="false"/>.</param>
    /// <returns><see langword="true"/> when all explicit tags are valid; otherwise <see langword="false"/>.</returns>
    public static bool TryResolveTags(
        string? explicitCulture,
        string? explicitUICulture,
        bool captureAmbient,
        int maxLength,
        out string? resolvedCulture,
        out string? resolvedUICulture,
        out string? invalidTag,
        out bool invalidIsUICulture
    )
    {
        return TryResolveTags(
            explicitCulture,
            explicitUICulture,
            captureAmbient,
            maxLength,
            TryGetCultureInfo,
            out resolvedCulture,
            out resolvedUICulture,
            out invalidTag,
            out invalidIsUICulture
        );
    }

    internal delegate bool TryResolveCulture(string? cultureCode, [NotNullWhen(true)] out CultureInfo? culture);

    internal static bool TryResolveTags(
        string? explicitCulture,
        string? explicitUICulture,
        bool captureAmbient,
        int maxLength,
        TryResolveCulture resolveCulture,
        out string? resolvedCulture,
        out string? resolvedUICulture,
        out string? invalidTag,
        out bool invalidIsUICulture
    )
    {
        invalidTag = null;
        invalidIsUICulture = false;

        if (explicitCulture is not null)
        {
            if (!_TryValidateExplicitTag(explicitCulture, maxLength, resolveCulture, out var normalizedCulture))
            {
                resolvedCulture = null;
                resolvedUICulture = null;
                invalidTag = explicitCulture;
                return false;
            }

            if (explicitUICulture is not null)
            {
                if (!_TryValidateExplicitTag(explicitUICulture, maxLength, resolveCulture, out var normalizedUICulture))
                {
                    resolvedCulture = null;
                    resolvedUICulture = null;
                    invalidTag = explicitUICulture;
                    invalidIsUICulture = true;
                    return false;
                }

                resolvedCulture = normalizedCulture;
                resolvedUICulture = normalizedUICulture;
                return true;
            }

            resolvedCulture = normalizedCulture;
            resolvedUICulture = normalizedCulture;
            return true;
        }

        if (explicitUICulture is not null)
        {
            if (!_TryValidateExplicitTag(explicitUICulture, maxLength, resolveCulture, out var normalizedUICulture))
            {
                resolvedCulture = null;
                resolvedUICulture = null;
                invalidTag = explicitUICulture;
                invalidIsUICulture = true;
                return false;
            }

            resolvedCulture = captureAmbient ? _TryCaptureAmbientName(CultureInfo.CurrentCulture, maxLength) : null;
            resolvedUICulture = normalizedUICulture;
            return true;
        }

        if (!captureAmbient)
        {
            resolvedCulture = null;
            resolvedUICulture = null;
            return true;
        }

        resolvedCulture = _TryCaptureAmbientName(CultureInfo.CurrentCulture, maxLength);
        resolvedUICulture = _TryCaptureAmbientName(CultureInfo.CurrentUICulture, maxLength);
        return true;
    }

    private static bool _TryValidateExplicitTag(
        string tag,
        int maxLength,
        TryResolveCulture resolveCulture,
        [NotNullWhen(true)] out string? normalizedName
    )
    {
        if (tag.Length > maxLength || !resolveCulture(tag, out var culture) || culture.Name.Length > maxLength)
        {
            normalizedName = null;
            return false;
        }

        normalizedName = culture.Name;
        return true;
    }

    private static string? _TryCaptureAmbientName(CultureInfo culture, int maxLength)
    {
        // A name the lookup refuses, such as one with a calendar extension, could not be restored where it is read.
        var name = culture.Name;
        return name.Length <= maxLength && IsValidCultureCode(name) ? name : null;
    }

    // Precomputed bounded lookup of supported non-invariant runtime cultures so untrusted inputs (such as wire
    // headers) never trigger CultureInfo.GetCultureInfo's unbounded process-wide cache or fail on valid ICU regions
    // (such as ar-001 or en-AE) that carry UserCustomCulture on some platforms.
    private static readonly FrozenDictionary<string, CultureInfo> _SupportedCultures = _BuildSupportedCultures();

    private static FrozenDictionary<string, CultureInfo> _BuildSupportedCultures()
    {
        var cultures = new Dictionary<string, CultureInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var enumerated in CultureInfo.GetCultures(CultureTypes.AllCultures))
        {
            if (string.IsNullOrEmpty(enumerated.Name))
            {
                continue;
            }

            var canonical = CultureInfo.GetCultureInfo(enumerated.Name);
            if (!string.IsNullOrEmpty(canonical.Name))
            {
                cultures.TryAdd(canonical.Name, canonical);
            }
        }

        if (cultures.Count == 0)
        {
            return cultures.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
        }

        // The runtime lists a script-specific culture only under its full name (zh-Hans-CN), while browsers, callers,
        // and stored tags use the short form (zh-CN). The short form keeps its own name, so a tag reads back unchanged.
        foreach (var name in cultures.Keys.ToArray())
        {
            if (name.Split('-') is not [var language, { Length: 4 }, var region])
            {
                continue;
            }

            var shortForm = $"{language}-{region}";

            if (!cultures.ContainsKey(shortForm) && _GetCultureOrDefault(shortForm) is { } culture)
            {
                cultures.Add(shortForm, culture);
            }
        }

        // Known legacy .NET / BCP-47 aliases and pseudo-locales that CultureInfo.GetCultures(AllCultures) does not
        // always enumerate under the alias name.
        ReadOnlySpan<string> knownAliases =
        [
            "zh-CHS",
            "zh-CHT",
            "no",
            "iw",
            "in",
            "ji",
            "tl",
            "sh",
            "sr-SP-Cyrl",
            "sr-SP-Latn",
            "qps-ploc",
            "qps-ploca",
            "qps-plocm",
        ];

        foreach (var alias in knownAliases)
        {
            if (cultures.ContainsKey(alias))
            {
                continue;
            }

            if (
                _GetCultureOrDefault(alias) is { } resolved
                && (
                    cultures.ContainsKey(resolved.Name)
                    || (
                        alias.StartsWith("qps-", StringComparison.OrdinalIgnoreCase)
                        && !resolved.CultureTypes.HasFlag(CultureTypes.UserCustomCulture)
                    )
                )
            )
            {
                cultures[alias] = resolved;
            }
        }

        return cultures.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
    }

    private static CultureInfo? _GetCultureOrDefault(string name)
    {
        try
        {
            var culture = CultureInfo.GetCultureInfo(name);
            return string.IsNullOrEmpty(culture.Name) ? null : culture;
        }
        catch (CultureNotFoundException)
        {
            // Unsupported on this platform or ICU build.
            return null;
        }
    }

    /// <summary>Determines whether <paramref name="cultureCode"/> names a culture supported by the runtime.</summary>
    /// <param name="cultureCode">The culture code to validate (for example <c>"en-US"</c>).</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="cultureCode"/> is non-blank and resolves to a known non-invariant culture; otherwise <see langword="false"/>.
    /// </returns>
    public static bool IsValidCultureCode(string? cultureCode)
    {
        return TryGetCultureInfo(cultureCode, out _);
    }

    /// <summary>
    /// Resolves <paramref name="cultureCode"/> to a read-only <see cref="CultureInfo"/> supported by the runtime
    /// using a bounded lookup of enumerated runtime cultures, their short forms without a script (such as
    /// <c>"zh-CN"</c>), legacy aliases, and pseudo-locales. Rejects blank values,
    /// surrounding white space, invariant aliases (such as <c>"und"</c>), and unknown tags without populating the
    /// runtime's global culture cache.
    /// </summary>
    /// <param name="cultureCode">The culture code to resolve (for example <c>"en-US"</c> or <c>"ar-EG"</c>).</param>
    /// <param name="culture">When this method returns <see langword="true"/>, the resolved read-only culture.</param>
    /// <returns><see langword="true"/> when <paramref name="cultureCode"/> resolves to a known non-invariant culture; otherwise <see langword="false"/>.</returns>
    public static bool TryGetCultureInfo(string? cultureCode, [NotNullWhen(true)] out CultureInfo? culture)
    {
        if (string.IsNullOrWhiteSpace(cultureCode))
        {
            culture = null;
            return false;
        }

        return _SupportedCultures.TryGetValue(cultureCode, out culture);
    }

    /// <summary>
    /// Extracts the neutral (language-only) portion of a culture name by stripping the region suffix,
    /// for example returning <c>"en"</c> from <c>"en-US"</c>.
    /// </summary>
    /// <param name="cultureName">The full culture name (e.g. <c>"en-US"</c>) to reduce to its base language code.</param>
    /// <returns>
    /// The substring before the first <c>'-'</c>, or <paramref name="cultureName"/> unchanged when it contains no <c>'-'</c>.
    /// </returns>
    public static string GetBaseCultureName(string cultureName)
    {
        return cultureName.Contains('-', StringComparison.Ordinal)
            ? cultureName[..cultureName.IndexOf('-', StringComparison.Ordinal)]
            : cultureName;
    }

    /// <summary>Sets both the current culture and current UI culture of the calling thread to <paramref name="culture"/>.</summary>
    /// <param name="culture">The <see cref="CultureInfo"/> to assign to the current thread.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="culture"/> is <see langword="null"/>.</exception>
    public static void SetCurrentThreadCulture(CultureInfo culture)
    {
        Argument.IsNotNull(culture);

        var currentThread = Thread.CurrentThread;
        currentThread.CurrentCulture = culture;
        currentThread.CurrentUICulture = culture;
    }
}
