// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Resources.Parsing;
using Headless.SourceGenerators;

namespace Headless.Generator.Resources.Emitting;

/// <summary>
/// Emits inline zero-allocation CLDR cardinal plural selection expressions for generated resource methods.
/// </summary>
internal static class CldrPluralEmitter
{
    /// <summary>
    /// Emits a C# expression selecting the appropriate plural form for <paramref name="culture"/> and integer count
    /// expression <paramref name="countExpr"/>, falling back to the required <c>other</c> form whenever a category is
    /// not explicitly defined in <paramref name="forms"/>.
    /// </summary>
    public static string BuildPluralExpression(
        string culture,
        string countExpr,
        EquatableArray<PluralFormTemplateModel> forms,
        Func<ParsedTemplateModel, string> renderTemplate
    )
    {
        var byCategory = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var form in forms)
        {
            byCategory[form.Category] = renderTemplate(form.Template);
        }

        var other = byCategory["other"];
        if (byCategory.Count == 1)
        {
            return other;
        }

        var lang = _TwoLetterLanguage(culture);

        return lang switch
        {
            "ar" => _BuildArabic(countExpr, byCategory, other),
            "fr" or "pt" or "hi" or "fa" => _BuildZeroOrOne(countExpr, byCategory, other),
            "ru" or "uk" or "sr" or "hr" or "bs" => _BuildEastSlavic(countExpr, byCategory, other),
            "pl" => _BuildPolish(countExpr, byCategory, other),
            "cs" or "sk" => _BuildWestSlavic(countExpr, byCategory, other),
            "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms" => _BuildZeroOnly(countExpr, byCategory, other),
            _ => _BuildDefaultOneOther(countExpr, byCategory, other),
        };
    }

    private static string _BuildArabic(string n, Dictionary<string, string> forms, string other)
    {
        // CLDR Arabic cardinal rules:
        // zero: n == 0; one: n == 1; two: n == 2; few: n % 100 in 3..10; many: n % 100 in 11..99; other: everything else.
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1L => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2L => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 100L is >= 3L and <= 10L => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n % 100L is >= 11L and <= 99L => {many}");
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildZeroOrOne(string n, Dictionary<string, string> forms, string other)
    {
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
            if (forms.TryGetValue("one", out var one))
            {
                arms.Add($"1L => {one}");
            }
        }
        else if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"0L or 1L => {one}");
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildEastSlavic(string n, Dictionary<string, string> forms, string other)
    {
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10L == 1L && __n % 100L != 11L => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 10L is >= 2L and <= 4L && __n % 100L is < 12L or > 14L => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add(
                $"var __n when __n % 10L == 0L || __n % 10L is >= 5L and <= 9L || __n % 100L is >= 11L and <= 14L => {many}"
            );
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildPolish(string n, Dictionary<string, string> forms, string other)
    {
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1L => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 10L is >= 2L and <= 4L && __n % 100L is < 12L or > 14L => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add(
                $"var __n when __n != 1L && (__n % 10L is 0L or 1L || __n % 10L is >= 5L and <= 9L || __n % 100L is >= 12L and <= 14L) => {many}"
            );
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildWestSlavic(string n, Dictionary<string, string> forms, string other)
    {
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1L => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"2L or 3L or 4L => {few}");
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildZeroOnly(string n, Dictionary<string, string> forms, string other)
    {
        if (forms.TryGetValue("zero", out var zero))
        {
            return $"({n} == 0L ? {zero} : {other})";
        }

        return other;
    }

    private static string _BuildDefaultOneOther(string n, Dictionary<string, string> forms, string other)
    {
        var abs = $"({n} < 0L ? -{n} : {n})";
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0L => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1L => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2L => {two}");
        }

        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({abs}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _TwoLetterLanguage(string culture)
    {
        if (string.IsNullOrEmpty(culture))
        {
            return "en";
        }

        var dash = culture.IndexOf('-');
        return (dash > 0 ? culture.Substring(0, dash) : culture).ToLowerInvariant();
    }
}
