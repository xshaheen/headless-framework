// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generator.Resources.Parsing;
using Headless.SourceGenerators;

namespace Headless.Generator.Resources.Emitting;

/// <summary>
/// Emits inline zero-allocation CLDR cardinal plural selection expressions for generated resource methods.
/// </summary>
internal static class CldrPluralEmitter
{
    private enum PluralRuleKind
    {
        Arabic,
        ZeroOrOneWithMany,
        OneWithMany,
        ZeroOrOne,
        EastSlavic,
        SouthSlavic,
        Polish,
        WestSlavic,
        Romanian,
        Lithuanian,
        Latvian,
        Slovenian,
        Hebrew,
        Irish,
        Welsh,
        Maltese,
        EndsInOneNotEleven,
        ZeroOnly,
        DefaultOneOther,
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="category"/> can be matched by the emitted CLDR cardinal
    /// rule for <paramref name="culture"/> (excluding categories that would otherwise be silently dropped).
    /// </summary>
    public static bool IsSupportedCategory(string culture, string category)
    {
        if (string.Equals(category, "other", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.Equals(category, "zero", StringComparison.Ordinal))
        {
            return true;
        }

        return _ResolveRule(culture) switch
        {
            PluralRuleKind.Arabic or PluralRuleKind.Irish or PluralRuleKind.Welsh or PluralRuleKind.Maltese => category
                is "one"
                    or "two"
                    or "few"
                    or "many",
            PluralRuleKind.ZeroOrOneWithMany or PluralRuleKind.OneWithMany => category is "one" or "many",
            PluralRuleKind.ZeroOrOne or PluralRuleKind.Latvian or PluralRuleKind.EndsInOneNotEleven => category
                is "one",
            PluralRuleKind.EastSlavic or PluralRuleKind.Polish => category is "one" or "few" or "many",
            PluralRuleKind.SouthSlavic
            or PluralRuleKind.WestSlavic
            or PluralRuleKind.Romanian
            or PluralRuleKind.Lithuanian => category is "one" or "few",
            PluralRuleKind.Slovenian => category is "one" or "two" or "few",
            PluralRuleKind.Hebrew => category is "one" or "two",
            PluralRuleKind.DefaultOneOther => category is "one",
            PluralRuleKind.ZeroOnly => false,
            _ => false,
        };
    }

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

        return _ResolveRule(culture) switch
        {
            PluralRuleKind.Arabic => _BuildArabic(countExpr, byCategory, other),
            PluralRuleKind.ZeroOrOneWithMany => _BuildZeroOrOne(countExpr, byCategory, other, includeMany: true),
            PluralRuleKind.OneWithMany => _BuildOneWithMany(countExpr, byCategory, other),
            PluralRuleKind.ZeroOrOne => _BuildZeroOrOne(countExpr, byCategory, other, includeMany: false),
            PluralRuleKind.EastSlavic => _BuildEastSlavic(countExpr, byCategory, other, includeMany: true),
            PluralRuleKind.SouthSlavic => _BuildEastSlavic(countExpr, byCategory, other, includeMany: false),
            PluralRuleKind.Polish => _BuildPolish(countExpr, byCategory, other),
            PluralRuleKind.WestSlavic => _BuildWestSlavic(countExpr, byCategory, other),
            PluralRuleKind.Romanian => _BuildRomanian(countExpr, byCategory, other),
            PluralRuleKind.Lithuanian => _BuildLithuanian(countExpr, byCategory, other),
            PluralRuleKind.Latvian => _BuildLatvian(countExpr, byCategory, other),
            PluralRuleKind.Slovenian => _BuildSlovenian(countExpr, byCategory, other),
            PluralRuleKind.Hebrew => _BuildOneTwoOther(countExpr, byCategory, other),
            PluralRuleKind.Irish => _BuildIrish(countExpr, byCategory, other),
            PluralRuleKind.Welsh => _BuildWelsh(countExpr, byCategory, other),
            PluralRuleKind.Maltese => _BuildMaltese(countExpr, byCategory, other),
            PluralRuleKind.EndsInOneNotEleven => _BuildEndsInOneNotEleven(countExpr, byCategory, other),
            PluralRuleKind.ZeroOnly => _BuildZeroOnly(countExpr, byCategory, other),
            _ => _BuildDefaultOneOther(countExpr, byCategory, other),
        };
    }

    private static PluralRuleKind _ResolveRule(string culture)
    {
        if (string.IsNullOrEmpty(culture))
        {
            return PluralRuleKind.DefaultOneOther;
        }

        if (string.Equals(culture, "pt-PT", StringComparison.OrdinalIgnoreCase))
        {
            return PluralRuleKind.OneWithMany;
        }

        var lang = _PrimaryLanguage(culture);

        return lang switch
        {
            "ar" => PluralRuleKind.Arabic,
            "fr" or "pt" => PluralRuleKind.ZeroOrOneWithMany,
            "es" or "it" or "ca" => PluralRuleKind.OneWithMany,
            "hi" or "fa" => PluralRuleKind.ZeroOrOne,
            "ru" or "uk" or "be" => PluralRuleKind.EastSlavic,
            "sr" or "hr" or "bs" => PluralRuleKind.SouthSlavic,
            "pl" => PluralRuleKind.Polish,
            "cs" or "sk" => PluralRuleKind.WestSlavic,
            "ro" => PluralRuleKind.Romanian,
            "lt" => PluralRuleKind.Lithuanian,
            "lv" => PluralRuleKind.Latvian,
            "sl" => PluralRuleKind.Slovenian,
            "he" or "iw" => PluralRuleKind.Hebrew,
            "ga" => PluralRuleKind.Irish,
            "cy" => PluralRuleKind.Welsh,
            "mt" => PluralRuleKind.Maltese,
            "is" or "mk" => PluralRuleKind.EndsInOneNotEleven,
            "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms" => PluralRuleKind.ZeroOnly,
            _ => PluralRuleKind.DefaultOneOther,
        };
    }

    // Unsigned magnitude avoids Int64 negation overflow on long.MinValue in both checked and unchecked builds.
    private static string _UnsignedAbs(string n) => $"unchecked((ulong)({n} < 0L ? -{n} : {n}))";

    private static string _FinishSwitch(string n, List<string> arms, string other)
    {
        if (arms.Count == 0)
        {
            return other;
        }

        arms.Add($"_ => {other}");
        return $"({_UnsignedAbs(n)}) switch {{ {string.Join(", ", arms)} }}";
    }

    private static string _BuildArabic(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 100UL is >= 3UL and <= 10UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n % 100UL is >= 11UL and <= 99UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildZeroOrOne(string n, Dictionary<string, string> forms, string other, bool includeMany)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
            if (forms.TryGetValue("one", out var one))
            {
                arms.Add($"1UL => {one}");
            }
        }
        else if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"0UL or 1UL => {one}");
        }

        if (includeMany && forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n > 0UL && __n % 1_000_000UL == 0UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildOneWithMany(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n > 0UL && __n % 1_000_000UL == 0UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildEastSlavic(string n, Dictionary<string, string> forms, string other, bool includeMany)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL && __n % 100UL != 11UL => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 10UL is >= 2UL and <= 4UL && __n % 100UL is < 12UL or > 14UL => {few}");
        }

        if (includeMany && forms.TryGetValue("many", out var many))
        {
            arms.Add(
                $"var __n when __n % 10UL == 0UL || __n % 10UL is >= 5UL and <= 9UL || __n % 100UL is >= 11UL and <= 14UL => {many}"
            );
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildPolish(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 10UL is >= 2UL and <= 4UL && __n % 100UL is < 12UL or > 14UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add(
                $"var __n when __n != 1UL && (__n % 10UL is 0UL or 1UL || __n % 10UL is >= 5UL and <= 9UL || __n % 100UL is >= 12UL and <= 14UL) => {many}"
            );
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildWestSlavic(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"2UL or 3UL or 4UL => {few}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildRomanian(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n != 1UL && (__n == 0UL || __n % 100UL is >= 1UL and <= 19UL) => {few}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildLithuanian(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL && __n % 100UL is < 11UL or > 19UL => {one}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 10UL is >= 2UL and <= 9UL && __n % 100UL is < 11UL or > 19UL => {few}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildLatvian(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"var __n when __n % 10UL == 0UL || __n % 100UL is >= 11UL and <= 19UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL && __n % 100UL != 11UL => {one}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildSlovenian(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 100UL == 1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"var __n when __n % 100UL == 2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 100UL is 3UL or 4UL => {few}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildIrish(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($">= 3UL and <= 6UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($">= 7UL and <= 10UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildWelsh(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"3UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"6UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildMaltese(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n == 0UL || __n % 100UL is >= 3UL and <= 10UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n % 100UL is >= 11UL and <= 19UL => {many}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildEndsInOneNotEleven(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL && __n % 100UL != 11UL => {one}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildZeroOnly(string n, Dictionary<string, string> forms, string other)
    {
        if (forms.TryGetValue("zero", out var zero))
        {
            return $"({n} == 0L ? {zero} : {other})";
        }

        return other;
    }

    private static string _BuildOneTwoOther(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildDefaultOneOther(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL => {one}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _PrimaryLanguage(string culture)
    {
        var dash = culture.IndexOf('-');
        return (dash > 0 ? culture.Substring(0, dash) : culture).ToLowerInvariant();
    }
}
