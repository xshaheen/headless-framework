// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Generators;
using Headless.Resources.Generator.Parsing;

namespace Headless.Resources.Generator.Emitting;

/// <summary>
/// Emits inline zero-allocation Unicode CLDR 48 cardinal plural selection expressions for integer counts in generated
/// resource methods.
/// </summary>
internal static class CldrPluralEmitter
{
    private enum PluralRuleKind
    {
        OtherOnly,
        ZeroOrOne,
        OneOther,
        CentralAtlasTamazight,
        EndsInOneNotEleven,
        Filipino,
        Latvian,
        ZeroOneOther,
        OneTwoOther,
        Tachelhit,
        Romanian,
        SouthSlavic,
        ZeroOrOneWithMany,
        OneWithMany,
        ScottishGaelic,
        Slovenian,
        WestSlavic,
        Polish,
        EastSlavic,
        Lithuanian,
        Samogitian,
        Breton,
        Maltese,
        Irish,
        Manx,
        Cornish,
        Arabic,
        Welsh,
    }

    private static readonly string[] _NoExpectedCategories = [];
    private static readonly string[] _ExpectedOne = ["one"];
    private static readonly string[] _ExpectedZeroOne = ["zero", "one"];
    private static readonly string[] _ExpectedOneTwo = ["one", "two"];
    private static readonly string[] _ExpectedOneFew = ["one", "few"];
    private static readonly string[] _ExpectedOneTwoFew = ["one", "two", "few"];
    private static readonly string[] _ExpectedOneFewMany = ["one", "few", "many"];
    private static readonly string[] _ExpectedOneTwoFewMany = ["one", "two", "few", "many"];

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="culture"/> maps to a built-in CLDR 48 cardinal plural rule.
    /// </summary>
    public static bool IsSupportedLocale(string culture) => _TryResolveRule(culture, out _);

    /// <summary>
    /// Returns the CLDR cardinal plural categories (beyond the always-required <c>other</c>) that a plural entry for
    /// <paramref name="culture"/> is expected to define. Exact-<c>0</c> <c>zero</c> forms and millions-only
    /// <c>many</c> forms (French, Portuguese, Spanish, Italian, Catalan, Breton) are exempt.
    /// </summary>
    public static IReadOnlyList<string> GetExpectedCategories(string culture)
    {
        if (!_TryResolveRule(culture, out var rule))
        {
            return _NoExpectedCategories;
        }

        return rule switch
        {
            PluralRuleKind.OtherOnly => _NoExpectedCategories,
            PluralRuleKind.OneOther
            or PluralRuleKind.ZeroOrOne
            or PluralRuleKind.CentralAtlasTamazight
            or PluralRuleKind.EndsInOneNotEleven
            or PluralRuleKind.Filipino
            or PluralRuleKind.ZeroOneOther
            or PluralRuleKind.ZeroOrOneWithMany
            or PluralRuleKind.OneWithMany => _ExpectedOne,
            PluralRuleKind.Latvian => _ExpectedZeroOne,
            PluralRuleKind.OneTwoOther => _ExpectedOneTwo,
            PluralRuleKind.Tachelhit
            or PluralRuleKind.Romanian
            or PluralRuleKind.SouthSlavic
            or PluralRuleKind.WestSlavic
            or PluralRuleKind.Lithuanian => _ExpectedOneFew,
            PluralRuleKind.ScottishGaelic
            or PluralRuleKind.Slovenian
            or PluralRuleKind.Samogitian
            or PluralRuleKind.Manx
            or PluralRuleKind.Breton => _ExpectedOneTwoFew,
            PluralRuleKind.EastSlavic or PluralRuleKind.Polish => _ExpectedOneFewMany,
            PluralRuleKind.Arabic
            or PluralRuleKind.Irish
            or PluralRuleKind.Welsh
            or PluralRuleKind.Maltese
            or PluralRuleKind.Cornish => _ExpectedOneTwoFewMany,
            _ => _NoExpectedCategories,
        };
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

        if (!_TryResolveRule(culture, out var rule))
        {
            return false;
        }

        return rule switch
        {
            PluralRuleKind.Arabic
            or PluralRuleKind.Irish
            or PluralRuleKind.Welsh
            or PluralRuleKind.Maltese
            or PluralRuleKind.Breton
            or PluralRuleKind.Cornish => category is "one" or "two" or "few" or "many",
            PluralRuleKind.ZeroOrOneWithMany or PluralRuleKind.OneWithMany => category is "one" or "many",
            PluralRuleKind.ZeroOrOne
            or PluralRuleKind.OneOther
            or PluralRuleKind.ZeroOneOther
            or PluralRuleKind.CentralAtlasTamazight
            or PluralRuleKind.EndsInOneNotEleven
            or PluralRuleKind.Filipino
            or PluralRuleKind.Latvian => category is "one",
            PluralRuleKind.EastSlavic or PluralRuleKind.Polish => category is "one" or "few" or "many",
            PluralRuleKind.Tachelhit
            or PluralRuleKind.SouthSlavic
            or PluralRuleKind.WestSlavic
            or PluralRuleKind.Romanian
            or PluralRuleKind.Lithuanian => category is "one" or "few",
            PluralRuleKind.ScottishGaelic
            or PluralRuleKind.Slovenian
            or PluralRuleKind.Samogitian
            or PluralRuleKind.Manx => category is "one" or "two" or "few",
            PluralRuleKind.OneTwoOther => category is "one" or "two",
            PluralRuleKind.OtherOnly => false,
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
        if (byCategory.Count == 1 || !_TryResolveRule(culture, out var rule))
        {
            return other;
        }

        return rule switch
        {
            PluralRuleKind.Arabic => _BuildArabic(countExpr, byCategory, other),
            PluralRuleKind.ZeroOrOneWithMany => _BuildZeroOrOne(countExpr, byCategory, other, includeMany: true),
            PluralRuleKind.OneWithMany => _BuildOneWithMany(countExpr, byCategory, other),
            PluralRuleKind.ZeroOrOne => _BuildZeroOrOne(countExpr, byCategory, other, includeMany: false),
            PluralRuleKind.CentralAtlasTamazight => _BuildCentralAtlasTamazight(countExpr, byCategory, other),
            PluralRuleKind.Filipino => _BuildFilipino(countExpr, byCategory, other),
            PluralRuleKind.EastSlavic => _BuildEastSlavic(countExpr, byCategory, other, includeMany: true),
            PluralRuleKind.SouthSlavic => _BuildEastSlavic(countExpr, byCategory, other, includeMany: false),
            PluralRuleKind.Polish => _BuildPolish(countExpr, byCategory, other),
            PluralRuleKind.WestSlavic => _BuildWestSlavic(countExpr, byCategory, other),
            PluralRuleKind.Tachelhit => _BuildTachelhit(countExpr, byCategory, other),
            PluralRuleKind.Romanian => _BuildRomanian(countExpr, byCategory, other),
            PluralRuleKind.Lithuanian => _BuildLithuanian(countExpr, byCategory, other),
            PluralRuleKind.Samogitian => _BuildSamogitian(countExpr, byCategory, other),
            PluralRuleKind.Latvian => _BuildLatvian(countExpr, byCategory, other),
            PluralRuleKind.ScottishGaelic => _BuildScottishGaelic(countExpr, byCategory, other),
            PluralRuleKind.Slovenian => _BuildSlovenian(countExpr, byCategory, other),
            PluralRuleKind.OneTwoOther => _BuildOneTwoOther(countExpr, byCategory, other),
            PluralRuleKind.Breton => _BuildBreton(countExpr, byCategory, other),
            PluralRuleKind.Irish => _BuildIrish(countExpr, byCategory, other),
            PluralRuleKind.Manx => _BuildManx(countExpr, byCategory, other),
            PluralRuleKind.Welsh => _BuildWelsh(countExpr, byCategory, other),
            PluralRuleKind.Maltese => _BuildMaltese(countExpr, byCategory, other),
            PluralRuleKind.Cornish => _BuildCornish(countExpr, byCategory, other),
            PluralRuleKind.EndsInOneNotEleven => _BuildEndsInOneNotEleven(countExpr, byCategory, other),
            PluralRuleKind.OtherOnly => _BuildOtherOnly(countExpr, byCategory, other),
            PluralRuleKind.OneOther or PluralRuleKind.ZeroOneOther => _BuildOneOther(countExpr, byCategory, other),
            _ => other,
        };
    }

    // Derived from Unicode CLDR 48 common/supplemental/plurals.xml (cardinal rules evaluated for integers: v=0, f=0, t=0, e=0).
    private static bool _TryResolveRule(string culture, out PluralRuleKind rule)
    {
        if (string.IsNullOrEmpty(culture))
        {
            rule = default;
            return false;
        }

        if (
            string.Equals(culture, "pt-PT", StringComparison.OrdinalIgnoreCase)
            || string.Equals(culture, "pt-Latn-PT", StringComparison.OrdinalIgnoreCase)
        )
        {
            rule = PluralRuleKind.OneWithMany;
            return true;
        }

        var lang = _PrimaryLanguage(culture);

        switch (lang)
        {
            case "bm"
            or "bo"
            or "dz"
            or "hnj"
            or "id"
            or "ig"
            or "ii"
            or "in"
            or "ja"
            or "jbo"
            or "jv"
            or "jw"
            or "kde"
            or "kea"
            or "km"
            or "ko"
            or "lkt"
            or "lo"
            or "ms"
            or "my"
            or "nqo"
            or "osa"
            or "root"
            or "sah"
            or "ses"
            or "sg"
            or "su"
            or "th"
            or "to"
            or "tpi"
            or "vi"
            or "wo"
            or "yo"
            or "yue"
            or "zh":
                rule = PluralRuleKind.OtherOnly;
                return true;

            case "ak"
            or "am"
            or "as"
            or "bho"
            or "bn"
            or "csw"
            or "doi"
            or "fa"
            or "ff"
            or "gu"
            or "guw"
            or "hi"
            or "hy"
            or "kab"
            or "kn"
            or "kok"
            or "ln"
            or "mg"
            or "nso"
            or "pa"
            or "pcm"
            or "si"
            or "ti"
            or "wa"
            or "zu":
                rule = PluralRuleKind.ZeroOrOne;
                return true;

            case "af"
            or "an"
            or "asa"
            or "ast"
            or "az"
            or "bal"
            or "bem"
            or "bez"
            or "bg"
            or "brx"
            or "ce"
            or "cgg"
            or "chr"
            or "ckb"
            or "da"
            or "de"
            or "dv"
            or "ee"
            or "el"
            or "en"
            or "eo"
            or "et"
            or "eu"
            or "fi"
            or "fo"
            or "fur"
            or "fy"
            or "gl"
            or "gsw"
            or "ha"
            or "haw"
            or "hu"
            or "ia"
            or "ie"
            or "io"
            or "jgo"
            or "ji"
            or "jmc"
            or "ka"
            or "kaj"
            or "kcg"
            or "kk"
            or "kkj"
            or "kl"
            or "ks"
            or "ksb"
            or "ku"
            or "ky"
            or "lb"
            or "lg"
            or "lij"
            or "mas"
            or "mgo"
            or "ml"
            or "mn"
            or "mr"
            or "nah"
            or "nb"
            or "nd"
            or "ne"
            or "nl"
            or "nn"
            or "nnh"
            or "no"
            or "nr"
            or "ny"
            or "nyn"
            or "om"
            or "or"
            or "os"
            or "pap"
            or "ps"
            or "rm"
            or "rof"
            or "rwk"
            or "saq"
            or "sc"
            or "sd"
            or "sdh"
            or "seh"
            or "sn"
            or "so"
            or "sq"
            or "ss"
            or "ssy"
            or "st"
            or "sv"
            or "sw"
            or "syr"
            or "ta"
            or "te"
            or "teo"
            or "tig"
            or "tk"
            or "tn"
            or "tr"
            or "ts"
            or "ug"
            or "ur"
            or "uz"
            or "ve"
            or "vo"
            or "vun"
            or "wae"
            or "xh"
            or "xog"
            or "yi":
                rule = PluralRuleKind.OneOther;
                return true;

            case "tzm":
                rule = PluralRuleKind.CentralAtlasTamazight;
                return true;

            case "is"
            or "mk":
                rule = PluralRuleKind.EndsInOneNotEleven;
                return true;

            case "ceb"
            or "fil"
            or "tl":
                rule = PluralRuleKind.Filipino;
                return true;

            case "lv"
            or "prg":
                rule = PluralRuleKind.Latvian;
                return true;

            case "blo"
            or "cv"
            or "ksh"
            or "lag":
                rule = PluralRuleKind.ZeroOneOther;
                return true;

            case "he"
            or "iw"
            or "iu"
            or "naq"
            or "sat"
            or "se"
            or "sma"
            or "smi"
            or "smj"
            or "smn"
            or "sms":
                rule = PluralRuleKind.OneTwoOther;
                return true;

            case "shi":
                rule = PluralRuleKind.Tachelhit;
                return true;

            case "mo"
            or "ro":
                rule = PluralRuleKind.Romanian;
                return true;

            case "bs"
            or "hr"
            or "sh"
            or "sr":
                rule = PluralRuleKind.SouthSlavic;
                return true;

            case "fr"
            or "pt":
                rule = PluralRuleKind.ZeroOrOneWithMany;
                return true;

            case "ca"
            or "es"
            or "it"
            or "lld"
            or "scn"
            or "vec":
                rule = PluralRuleKind.OneWithMany;
                return true;

            case "gd":
                rule = PluralRuleKind.ScottishGaelic;
                return true;

            case "dsb"
            or "hsb"
            or "sl":
                rule = PluralRuleKind.Slovenian;
                return true;

            case "cs"
            or "sk":
                rule = PluralRuleKind.WestSlavic;
                return true;

            case "pl":
                rule = PluralRuleKind.Polish;
                return true;

            case "be"
            or "ru"
            or "uk":
                rule = PluralRuleKind.EastSlavic;
                return true;

            case "lt":
                rule = PluralRuleKind.Lithuanian;
                return true;

            case "sgs":
                rule = PluralRuleKind.Samogitian;
                return true;

            case "br":
                rule = PluralRuleKind.Breton;
                return true;

            case "mt":
                rule = PluralRuleKind.Maltese;
                return true;

            case "ga":
                rule = PluralRuleKind.Irish;
                return true;

            case "gv":
                rule = PluralRuleKind.Manx;
                return true;

            case "kw":
                rule = PluralRuleKind.Cornish;
                return true;

            case "ar"
            or "ars":
                rule = PluralRuleKind.Arabic;
                return true;

            case "cy":
                rule = PluralRuleKind.Welsh;
                return true;

            default:
                rule = default;
                return false;
        }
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

    private static string _BuildCentralAtlasTamazight(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
            if (forms.TryGetValue("one", out var one))
            {
                arms.Add($"1UL or (>= 11UL and <= 99UL) => {one}");
            }
        }
        else if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"0UL or 1UL or (>= 11UL and <= 99UL) => {one}");
        }

        return _FinishSwitch(n, arms, other);
    }

    private static string _BuildFilipino(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL is not (4UL or 6UL or 9UL) => {one}");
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

    private static string _BuildTachelhit(string n, Dictionary<string, string> forms, string other)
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

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($">= 2UL and <= 10UL => {few}");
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

    private static string _BuildSamogitian(string n, Dictionary<string, string> forms, string other)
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

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add(
                $"var __n when __n != 2UL && __n % 10UL is >= 2UL and <= 9UL && __n % 100UL is < 11UL or > 19UL => {few}"
            );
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

    private static string _BuildScottishGaelic(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"1UL or 11UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"2UL or 12UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"(>= 3UL and <= 10UL) or (>= 13UL and <= 19UL) => {few}");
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

    private static string _BuildBreton(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL && __n % 100UL is not (11UL or 71UL or 91UL) => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"var __n when __n % 10UL == 2UL && __n % 100UL is not (12UL or 72UL or 92UL) => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add(
                $"var __n when __n % 10UL is 3UL or 4UL or 9UL && __n % 100UL is not ((>= 10UL and <= 19UL) or (>= 70UL and <= 79UL) or (>= 90UL and <= 99UL)) => {few}"
            );
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n > 0UL && __n % 1_000_000UL == 0UL => {many}");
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

    private static string _BuildManx(string n, Dictionary<string, string> forms, string other)
    {
        var arms = new List<string>();

        if (forms.TryGetValue("zero", out var zero))
        {
            arms.Add($"0UL => {zero}");
        }

        if (forms.TryGetValue("one", out var one))
        {
            arms.Add($"var __n when __n % 10UL == 1UL => {one}");
        }

        if (forms.TryGetValue("two", out var two))
        {
            arms.Add($"var __n when __n % 10UL == 2UL => {two}");
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 100UL is 0UL or 20UL or 40UL or 60UL or 80UL => {few}");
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

    private static string _BuildCornish(string n, Dictionary<string, string> forms, string other)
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
            arms.Add(
                $"var __n when __n % 100UL is 2UL or 22UL or 42UL or 62UL or 82UL || (__n % 1000UL == 0UL && __n % 100_000UL is (>= 1000UL and <= 20_000UL) or 40_000UL or 60_000UL or 80_000UL) || (__n != 0UL && __n % 1_000_000UL == 100_000UL) => {two}"
            );
        }

        if (forms.TryGetValue("few", out var few))
        {
            arms.Add($"var __n when __n % 100UL is 3UL or 23UL or 43UL or 63UL or 83UL => {few}");
        }

        if (forms.TryGetValue("many", out var many))
        {
            arms.Add($"var __n when __n != 1UL && __n % 100UL is 1UL or 21UL or 41UL or 61UL or 81UL => {many}");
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

    private static string _BuildOtherOnly(string n, Dictionary<string, string> forms, string other)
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

    private static string _BuildOneOther(string n, Dictionary<string, string> forms, string other)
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
