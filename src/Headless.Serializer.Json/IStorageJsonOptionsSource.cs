// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Serializer;

/// <summary>
/// Implemented by a service whose typed helpers are extension methods, so the helpers write the application's values
/// with the host's JSON options instead of the shared preset.
/// </summary>
/// <remarks>
/// The framework's blob stores and its settings and features managers implement it. A replacement or a decorator that
/// does not falls back to <see cref="JsonConstants.DefaultStorageJsonOptions"/>, which ignores the host's
/// <see cref="EnumNaming"/>; a decorator returns <see cref="StorageJson.For"/> over the service it wraps.
/// </remarks>
[PublicAPI]
public interface IStorageJsonOptionsSource
{
    /// <summary>The read-only options the application's stored values are written and read with.</summary>
    JsonSerializerOptions StorageJsonOptions { get; }
}

/// <summary>Finds the JSON options a service stores application values with.</summary>
[PublicAPI]
public static class StorageJson
{
    /// <summary>
    /// The options <paramref name="service"/> supplies through <see cref="IStorageJsonOptionsSource"/>, or
    /// <see cref="JsonConstants.DefaultStorageJsonOptions"/> when it supplies none.
    /// </summary>
    public static JsonSerializerOptions For(object? service)
    {
        return (service as IStorageJsonOptionsSource)?.StorageJsonOptions ?? JsonConstants.DefaultStorageJsonOptions;
    }

    /// <summary>
    /// The options of the host <paramref name="services"/> belongs to: its <see cref="EnumNaming.StorageJsonOptions"/>, or
    /// <see cref="JsonConstants.DefaultStorageJsonOptions"/> without a naming.
    /// </summary>
    public static JsonSerializerOptions ForHost(IServiceProvider services)
    {
        return services.GetService<EnumNaming>()?.StorageJsonOptions ?? JsonConstants.DefaultStorageJsonOptions;
    }
}
