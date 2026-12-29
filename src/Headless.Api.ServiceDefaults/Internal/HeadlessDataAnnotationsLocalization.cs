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
    // FormatException when it names arguments the other attribute does not pass.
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
        var name = assembly.GetName().Name;

        // .NET's own attributes with a built-in name, such as MVC's CompareAttribute, derive from the built-in one.
        if (
            name is null
            || name.StartsWith("System.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.", StringComparison.Ordinal)
        )
        {
            return [];
        }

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
            )
            .Select(type => type!.Name + _KeySuffix)
            .ToFrozenSet(StringComparer.Ordinal);
    }

    // ASP.NET Core creates one instance per failed attribute, so it can remember what the first lookup asked for.
    private sealed class FallbackStringLocalizer(IStringLocalizer inner, Type declaringType) : IStringLocalizer
    {
        private bool _isFirstLookup = true;
        private bool _hasExplicitErrorMessage;
        private string? _firstConventionKey;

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

                if (_IsConventionKey(name))
                {
                    _firstConventionKey ??= name;
                }
                // An ErrorMessage the application wrote and did not translate is the message it wants.
                else if (isFirstLookup && !_DefaultErrorMessages.Contains(name))
                {
                    _hasExplicitErrorMessage = true;
                }

                var language = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;

                if (
                    _hasExplicitErrorMessage
                    || !string.Equals(language, "ar", StringComparison.Ordinal)
                    || !_Messages.TryGetValue(name, out var message)
                    || (!_IsOnBuiltInMember(name, message.Attribute) && _IsShadowed(name))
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

        private bool _IsConventionKey(string key)
        {
            return key.EndsWith(_KeySuffix, StringComparison.Ordinal)
                && key.StartsWith(_KeyPrefix(), StringComparison.Ordinal);
        }

        // The key segment ASP.NET Core builds: a nullable's underlying type, without the generic arity.
        private string _KeyPrefix()
        {
            var typeName = (Nullable.GetUnderlyingType(declaringType) ?? declaringType).Name;
            var arityIndex = typeName.IndexOf('`', StringComparison.Ordinal);

            return (arityIndex < 0 ? typeName : typeName[..arityIndex]) + "_";
        }

        // True when every attribute of that name on the failing member is the built-in one, which makes another
        // assembly's attribute of the same name irrelevant. A handler parameter has no member to look at.
        private bool _IsOnBuiltInMember(string key, Type builtIn)
        {
            // The member key is {Type}_{Member}_{Attribute}_Error, and the key asked for here is its last part.
            var prefixLength = _KeyPrefix().Length;

            if (_firstConventionKey is null || _firstConventionKey.Length <= prefixLength + key.Length + 1)
            {
                return false;
            }

            var attributes = _GetMemberAttributes(_firstConventionKey[prefixLength..^(key.Length + 1)])
                .Where(attribute => string.Equals(attribute.GetType().Name + _KeySuffix, key, StringComparison.Ordinal))
                .ToArray();

            return attributes.Length > 0 && Array.TrueForAll(attributes, builtIn.IsInstanceOfType);
        }

        // ASP.NET Core's generated resolver validates a member with the attributes of the property and of the
        // constructor parameter named like it, so a positional record can carry them on either.
        private IEnumerable<Attribute> _GetMemberAttributes(string member)
        {
            var type = Nullable.GetUnderlyingType(declaringType) ?? declaringType;

            var onProperties = type.GetProperties()
                .Where(property => string.Equals(property.Name, member, StringComparison.Ordinal))
                .SelectMany(property => Attribute.GetCustomAttributes(property, typeof(ValidationAttribute)));

            var onParameters = type.GetConstructors()
                .SelectMany(constructor => constructor.GetParameters())
                .Where(parameter => string.Equals(parameter.Name, member, StringComparison.OrdinalIgnoreCase))
                .SelectMany(parameter => Attribute.GetCustomAttributes(parameter, typeof(ValidationAttribute)));

            return onProperties.Concat(onParameters);
        }
    }
}
