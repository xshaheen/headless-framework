// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using System.Reflection;
using Headless.Checks;
using Headless.Serializer.Converters;

namespace Headless.Serializer;

/// <summary>
/// The one spelling a host gives its enum values: in HTTP JSON, route, query, header, and form values, the OpenAPI
/// document, the application JSON the framework stores and sends, and, when <see cref="Storage"/> says so, EF Core
/// columns. Register it with <c>AddHeadlessEnumNaming</c>; inject it to spell or read a value yourself.
/// </summary>
/// <remarks>
/// <para>
/// A <see cref="JsonStringEnumMemberNameAttribute"/> on a member wins over <see cref="Policy"/>, and a
/// <see cref="FlagsAttribute"/> combination is a comma-separated list. Reading follows <c>System.Text.Json</c>, so a
/// parameter and a JSON body accept the same text: the exact name, or the C# name in any casing of a member the policy
/// renamed. That second form keeps text written before the naming readable. A number is never a name.
/// </para>
/// <para>
/// Enums the framework declares keep their stored spelling, because the framework's own tables and queries name them.
/// </para>
/// </remarks>
[PublicAPI]
public sealed class EnumNaming
{
    // The product every assembly built from this repository's src/ carries (src/Directory.Build.props).
    private const string _FrameworkProduct = "Headless Framework";

    private static readonly ConcurrentDictionary<Assembly, bool> _FrameworkAssemblies = new();

    private readonly ConcurrentDictionary<Type, EnumNames> _names = new();
    private readonly Lazy<JsonSerializerOptions> _storageJsonOptions;

    /// <summary>Creates a naming from a policy and a choice for EF Core columns.</summary>
    /// <param name="policy">The policy, such as <see cref="JsonNamingPolicy.SnakeCaseLower"/>.</param>
    /// <param name="storage">
    /// How EF Core stores the application's enum columns; it changes nothing else, so code that only spells and reads names
    /// can leave it out.
    /// </param>
    /// <exception cref="ArgumentNullException"><paramref name="policy"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException"><paramref name="storage"/> is not a declared value.</exception>
    public EnumNaming(JsonNamingPolicy policy, EnumStorageNaming storage = EnumStorageNaming.MemberName)
    {
        Policy = Argument.IsNotNull(policy);
        Storage = Argument.IsInEnum(storage);
        _storageJsonOptions = new(_CreateStorageJsonOptions);
    }

    /// <summary>The policy that turns a member name into its spelling.</summary>
    public JsonNamingPolicy Policy { get; }

    /// <summary>How EF Core stores the application's enum columns.</summary>
    public EnumStorageNaming Storage { get; }

    /// <summary>
    /// Shared, read-only storage options with this naming: <see cref="JsonConstants.DefaultStorageJsonOptions"/> with the
    /// application's enums spelled by <see cref="Policy"/>.
    /// </summary>
    public JsonSerializerOptions StorageJsonOptions => _storageJsonOptions.Value;

    /// <summary>The spelling of <paramref name="value"/>, such as <c>in_progress</c>.</summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="value"/> is neither a declared member nor a combination of declared flags.
    /// </exception>
    public string GetName<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        return For<TEnum>().GetName(value)
            ?? throw new ArgumentOutOfRangeException(
                nameof(value),
                value,
                $"The value is not a member of {typeof(TEnum).Name}, so it has no name."
            );
    }

    /// <summary>Reads a value from its spelling.</summary>
    /// <returns>
    /// <see langword="false"/> for <see langword="null"/>, an empty text, an unknown name, a number, or a list for an enum
    /// without <see cref="FlagsAttribute"/>.
    /// </returns>
    public bool TryParse<TEnum>([NotNullWhen(true)] string? text, out TEnum value)
        where TEnum : struct, Enum
    {
        return TryParse(text.AsSpan(), out value);
    }

    /// <inheritdoc cref="TryParse{TEnum}(string?, out TEnum)"/>
    public bool TryParse<TEnum>(ReadOnlySpan<char> text, out TEnum value)
        where TEnum : struct, Enum
    {
        return For<TEnum>().TryParse(text, out value);
    }

    internal EnumNames For<TEnum>()
        where TEnum : struct, Enum
    {
        // Almost every process has one naming, so its names are one field read away; any other naming looks its own up.
        var first = First<TEnum>.Names;

        if (first is not null && ReferenceEquals(first.Owner, this))
        {
            return first;
        }

        var names = _For(typeof(TEnum));
        First<TEnum>.Names ??= names;

        return names;
    }

    internal EnumNames For(Type type) => _For(type);

    /// <summary>
    /// Creates a converter that reads and writes every enum with this naming and refuses a number, for a
    /// <see cref="JsonSerializerOptions"/> the framework does not configure.
    /// </summary>
    [RequiresDynamicCode("Creates a converter per enum type at run time.")]
    public JsonConverterFactory CreateJsonConverter()
    {
        return new NamedEnumJsonFactory(this);
    }

    /// <summary>
    /// Turns the spelling into the C# member names <c>Enum.TryParse</c> reads, for binders that parse an enum with it.
    /// </summary>
    internal bool TryGetMemberNames(Type enumType, ReadOnlySpan<char> text, [NotNullWhen(true)] out string? memberNames)
    {
        return _For(enumType).TryGetMemberNames(text, out memberNames);
    }

    /// <summary>
    /// Replaces the enum converter a Headless preset added with one that spells application enums by this naming; an
    /// application's own enum converter stays.
    /// </summary>
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "Replaces a converter the reflection-based presets already added; consumers should use source generation for AOT scenarios."
    )]
    internal void ApplyToStorage(JsonSerializerOptions options)
    {
        for (var index = 0; index < options.Converters.Count; index++)
        {
            if (options.Converters[index] is PresetEnumJsonConverter)
            {
                options.Converters[index] = new StorageEnumJsonConverter(this);
            }
        }
    }

    /// <summary>Whether the framework, not the application, declares <paramref name="type"/>.</summary>
    internal static bool IsFrameworkType(Type type)
    {
        return _FrameworkAssemblies.GetOrAdd(type.Assembly, static assembly =>
            string.Equals(
                assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product,
                _FrameworkProduct,
                StringComparison.Ordinal
            )
        );
    }

    private EnumNames _For(Type enumType)
    {
        return _names.GetOrAdd(enumType, static (type, naming) => new EnumNames(type, naming), this);
    }

    private static class First<TEnum>
        where TEnum : struct, Enum
    {
        public static EnumNames? Names { get; set; }
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:RequiresUnreferencedCode",
        Justification = "The storage preset uses the reflection-based serializer by default; consumers should use source generation for AOT/trimmed scenarios."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:RequiresDynamicCode",
        Justification = "The storage preset uses the reflection-based serializer by default; consumers should use source generation for AOT scenarios."
    )]
    private JsonSerializerOptions _CreateStorageJsonOptions()
    {
        var options = JsonConstants.CreateStorageJsonOptions(this);
        options.MakeReadOnly(populateMissingResolver: true);

        return options;
    }
}
