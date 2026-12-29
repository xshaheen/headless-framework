// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Frozen;
using System.ComponentModel.DataAnnotations;
using System.Reflection;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Validation;

namespace Headless.Api.ServiceDefaults.Internal;

/// <summary>
/// Supplies Arabic text for the default messages of the built-in DataAnnotations attributes to ASP.NET Core's
/// validation, behind whatever localizer the application configured.
/// </summary>
/// <remarks>
/// <para>
/// ASP.NET Core asks one localizer per failed attribute for, in order: the attribute's <c>ErrorMessage</c> when it has
/// one, <c>{Type}_{Member}_{Attribute}_Error</c>, <c>{Type}_{Attribute}_Error</c>, and <c>{Attribute}_Error</c>. It
/// passes no attribute instance. The application's localizer answers first; the fallback answers only the last key, so
/// every application resource outranks it.
/// </para>
/// <para>Other languages get no fallback, so they keep .NET's own messages and their exact phrasing.</para>
/// </remarks>
internal static class HeadlessDataAnnotationsLocalization
{
    private const string _KeySuffix = "_Error";

    // The namespace of a helper that .NET compiles, as internal, into several of its packages, and the public key token
    // those packages are signed with.
    private const string _DotNetSharedValidationNamespace = "Microsoft.Shared.Data.Validation";
    private static readonly byte[] _DotNetPublicKeyToken = Convert.FromHexString("31bf3856ad364e35");

    private static readonly FrozenDictionary<string, (Type Attribute, Func<string> Text)> _Messages = new (
        Type Attribute,
        Func<string> Text
    )[]
    {
        (typeof(AllowedValuesAttribute), static () => DataAnnotationsText.AllowedValues()),
        (typeof(Base64StringAttribute), static () => DataAnnotationsText.Base64String()),
        (typeof(CompareAttribute), static () => DataAnnotationsText.Compare()),
        (typeof(CreditCardAttribute), static () => DataAnnotationsText.CreditCard()),
        (typeof(DataTypeAttribute), static () => DataAnnotationsText.DataType()),
        (typeof(DeniedValuesAttribute), static () => DataAnnotationsText.DeniedValues()),
        (typeof(EmailAddressAttribute), static () => DataAnnotationsText.EmailAddress()),
        (typeof(EnumDataTypeAttribute), static () => DataAnnotationsText.EnumDataType()),
        (typeof(FileExtensionsAttribute), static () => DataAnnotationsText.FileExtensions()),
        (typeof(LengthAttribute), static () => DataAnnotationsText.Length()),
        (typeof(MaxLengthAttribute), static () => DataAnnotationsText.MaxLength()),
        (typeof(MinLengthAttribute), static () => DataAnnotationsText.MinLength()),
        (typeof(PhoneAttribute), static () => DataAnnotationsText.Phone()),
        (typeof(RangeAttribute), static () => DataAnnotationsText.Range()),
        (typeof(RegularExpressionAttribute), static () => DataAnnotationsText.RegularExpression()),
        (typeof(RequiredAttribute), static () => DataAnnotationsText.Required()),
        (typeof(StringLengthAttribute), static () => DataAnnotationsText.StringLength()),
        (typeof(UrlAttribute), static () => DataAnnotationsText.Url()),
    }.ToFrozenDictionary(message => message.Attribute.Name + _KeySuffix, StringComparer.Ordinal);

    // These attributes report their default text through ErrorMessage, so ASP.NET Core looks it up as though the
    // application had written it.
    private static readonly FrozenSet<string> _DefaultErrorMessages = new ValidationAttribute[]
    {
        new AllowedValuesAttribute(),
        new Base64StringAttribute(),
        new CreditCardAttribute(),
        new DeniedValuesAttribute(),
        new EmailAddressAttribute(),
        new FileExtensionsAttribute(),
        new PhoneAttribute(),
        new UrlAttribute(),
    }
        .Select(attribute => attribute.ErrorMessage!)
        .ToFrozenSet(StringComparer.Ordinal);

    private static readonly ConditionalWeakTable<Assembly, FrozenSet<string>> _ShadowedKeys = [];

    public static void Configure(ValidationOptions options)
    {
        var provider = options.LocalizerProvider;
        // A null localizer is passed through so that ASP.NET Core reports the misconfigured provider itself.
        options.LocalizerProvider = (type, factory) =>
            provider(type, factory) is { } inner ? new FallbackStringLocalizer(inner, type) : null!;
    }

    // An application or library attribute can share a built-in attribute's name without deriving from it. The keys
    // carry only the simple name, so the built-in wording would replace that attribute's own message, or throw
    // FormatException when it names arguments the other attribute does not pass. The guard covers the whole process
    // because nothing the localizer receives says whether the attribute sits on a member or on a handler parameter.
    private static bool _IsShadowed(string key)
    {
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (_ShadowedKeys.GetValue(assembly, _FindShadowedKeys).Contains(key))
            {
                return true;
            }
        }

        return false;
    }

    private static FrozenSet<string> _FindShadowedKeys(Assembly assembly)
    {
        // The assembly that declares the built-in attributes holds nothing that competes with them. Every other one is
        // scanned whatever its name, because a library can be named like a .NET one. A .NET attribute with a built-in
        // name, such as MVC's CompareAttribute, derives from the built-in one and so does not count.
        if (assembly == typeof(ValidationAttribute).Assembly)
        {
            return [];
        }

        var isDotNetPackage = assembly.GetName().GetPublicKeyToken().AsSpan().SequenceEqual(_DotNetPublicKeyToken);
        Type?[] types;

        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            types = exception.Types;
        }

        return types
            .Where(type =>
                type is not null
                && type.IsSubclassOf(typeof(ValidationAttribute))
                && _Messages.TryGetValue(type.Name + _KeySuffix, out var message)
                && !message.Attribute.IsAssignableFrom(type)
                // Microsoft.Extensions.Http.Resilience, which these defaults reference, carries such a LengthAttribute.
                // Counting it would only drop the Arabic [Length] text, since nothing outside that package can use it.
                // The namespace alone does not prove that: an application can copy the helper's source, and its own
                // internal attribute must count.
                && !(
                    isDotNetPackage
                    && !type.IsVisible
                    && string.Equals(type.Namespace, _DotNetSharedValidationNamespace, StringComparison.Ordinal)
                )
            )
            .Select(type => type!.Name + _KeySuffix)
            .ToFrozenSet(StringComparer.Ordinal);
    }

    // ASP.NET Core creates one instance per failed attribute, so it can remember what the first lookup asked for.
    private sealed class FallbackStringLocalizer(IStringLocalizer inner, Type declaringType) : IStringLocalizer
    {
        private bool _isFirstLookup = true;
        private bool _hasExplicitErrorMessage;

        public LocalizedString this[string name]
        {
            get
            {
                var result = inner[name];
                var isFirstLookup = _isFirstLookup;
                _isFirstLookup = false;

                if (!result.ResourceNotFound)
                {
                    return result;
                }

                // An ErrorMessage the application wrote and did not translate is the message it wants.
                if (isFirstLookup && !_IsConventionKey(name) && !_DefaultErrorMessages.Contains(name))
                {
                    _hasExplicitErrorMessage = true;
                }

                var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

                if (
                    _hasExplicitErrorMessage
                    || !string.Equals(language, "ar", StringComparison.Ordinal)
                    || !_Messages.TryGetValue(name, out var message)
                    || _IsShadowed(name)
                )
                {
                    return result;
                }

                return new LocalizedString(name, message.Text(), resourceNotFound: false);
            }
        }

        public LocalizedString this[string name, params object[] arguments] => inner[name, arguments];

        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures)
        {
            return inner.GetAllStrings(includeParentCultures);
        }

        // The key segment ASP.NET Core builds: a nullable's underlying type, without the generic arity.
        private bool _IsConventionKey(string key)
        {
            var typeName = (Nullable.GetUnderlyingType(declaringType) ?? declaringType).Name;
            var arityIndex = typeName.IndexOf('`', StringComparison.Ordinal);
            var segment = arityIndex < 0 ? typeName : typeName[..arityIndex];

            return key.EndsWith(_KeySuffix, StringComparison.Ordinal)
                && key.StartsWith(segment + "_", StringComparison.Ordinal);
        }
    }
}
