// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Headless.Serializer;

namespace Headless.Jobs;

/// <summary>
/// Resolves job payload metadata through the configured <see cref="JsonSerializerOptions"/> instead of the
/// reflection-only serializer overloads, so Core stays trim- and AOT-safe and the application decides where metadata
/// comes from: reflection by default, or a <c>JsonSerializerContext</c> in trimmed and native AOT apps.
/// </summary>
internal static class JobsRequestJson
{
    /// <summary>
    /// General-default options whose metadata comes from reflection when the app allows reflection-based
    /// serialization, and from nowhere when it does not; such an app registers a <c>JsonSerializerContext</c> through
    /// <c>ConfigureRequestJsonOptions</c>.
    /// </summary>
    public static JsonSerializerOptions DefaultOptions { get; } = _CreateDefaultOptions();

    /// <summary>
    /// Makes <paramref name="options"/> usable through <see cref="JsonSerializerOptions.GetTypeInfo"/>, which throws
    /// for options without a resolver even when reflection is enabled: a missing resolver is filled the way
    /// <see cref="DefaultOptions"/> fills it, and the options are locked. Read-only options already have a resolver.
    /// </summary>
    public static JsonSerializerOptions Prepare(JsonSerializerOptions options)
    {
        if (!options.IsReadOnly)
        {
            options.TypeInfoResolver ??= _CreateDefaultResolver();
            options.MakeReadOnly();
        }

        return options;
    }

    /// <summary>
    /// Spells the application's enums in a request by the host's naming, unless the application configured its own enum
    /// converter. A number still reads, because requests are written with numbers without a naming and a stored job
    /// outlives the deploy that adds one.
    /// </summary>
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "The converter is added only where dynamic code is supported; a native AOT app declares one per enum on its JsonSerializerContext."
    )]
    public static JsonSerializerOptions WithEnumNaming(JsonSerializerOptions options, EnumNaming? naming)
    {
        if (
            naming is null
            || !RuntimeFeature.IsDynamicCodeSupported
            || options.Converters.Any(x => x is JsonStringEnumConverter)
        )
        {
            return options;
        }

        var named = new JsonSerializerOptions(options);
        named.Converters.Add(new JobEnumJsonConverter(naming));

        return named;
    }

    public static JsonTypeInfo<T> TypeInfo<T>(JsonSerializerOptions options) =>
        (JsonTypeInfo<T>)options.GetTypeInfo(typeof(T));

    private static JsonSerializerOptions _CreateDefaultOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.General)
        {
            TypeInfoResolver = _CreateDefaultResolver(),
        };
        options.MakeReadOnly();
        return options;
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2026:Members annotated with 'RequiresUnreferencedCodeAttribute' require dynamic access otherwise can break functionality when trimming application code",
        Justification = "The reflection resolver is created only when JsonSerializer.IsReflectionEnabledByDefault is true. Trimmed and native AOT publishing turn that feature switch off, and the trimmer removes this branch."
    )]
    [UnconditionalSuppressMessage(
        "AOT",
        "IL3050:Calling members annotated with 'RequiresDynamicCodeAttribute' may break functionality when AOT compiling.",
        Justification = "The reflection resolver is created only when JsonSerializer.IsReflectionEnabledByDefault is true. Native AOT publishing turns that feature switch off, and the trimmer removes this branch."
    )]
    private static IJsonTypeInfoResolver _CreateDefaultResolver() =>
        JsonSerializer.IsReflectionEnabledByDefault
            ? new DefaultJsonTypeInfoResolver()
            : JsonTypeInfoResolver.Combine();

    /// <summary>
    /// Leaves the framework's enums alone, and an enum a number was written for readable; see
    /// <see cref="WithEnumNaming"/>.
    /// </summary>
    [RequiresDynamicCode("JsonStringEnumConverter creates a converter per enum type at run time.")]
    private sealed class JobEnumJsonConverter(EnumNaming naming) : JsonConverterFactory
    {
        private readonly JsonStringEnumConverter _inner = new(naming.Policy, allowIntegerValues: true);

        public override bool CanConvert(Type typeToConvert) =>
            typeToConvert.IsEnum && !EnumNaming.IsFrameworkType(typeToConvert);

        public override JsonConverter? CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            _inner.CreateConverter(typeToConvert, options);
    }
}
