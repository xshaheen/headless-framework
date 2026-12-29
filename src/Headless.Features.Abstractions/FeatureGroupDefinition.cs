// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Checks;
using Headless.Primitives;
using Headless.Serializer;

namespace Headless.Features;

/// <summary>Describes a logical group that organizes one or more related <see cref="FeatureDefinition"/> instances.</summary>
public sealed class FeatureGroupDefinition : ICanAddChildFeature, IHasExtraProperties
{
    private readonly List<FeatureDefinition> _features;
    private readonly JsonSerializerOptions _storageJsonOptions;

    /// <summary>Creates a new <see cref="FeatureGroupDefinition"/> with the specified name.</summary>
    /// <param name="name">Unique name of the group.</param>
    /// <param name="displayName">Human-readable display name. Defaults to <paramref name="name"/> when <see langword="null"/>.</param>
    /// <param name="storageJsonOptions">The options that write a default value as stored text.</param>
    internal FeatureGroupDefinition(
        string name,
        string? displayName = null,
        JsonSerializerOptions? storageJsonOptions = null
    )
    {
        _storageJsonOptions = storageJsonOptions ?? JsonConstants.DefaultStorageJsonOptions;
        Name = Argument.IsNotNullOrWhiteSpace(name);
        DisplayName = displayName ?? Name;
        _features = [];
    }

    /// <summary>Unique name of the group.</summary>
    public string Name { get; }

    /// <summary>Display name of the group.</summary>
    [field: AllowNull, MaybeNull]
    public string DisplayName
    {
        get;
        set => field = Argument.IsNotNullOrWhiteSpace(value);
    }

    /// <summary>List of features in this group.</summary>
    public IReadOnlyList<FeatureDefinition> Features => _features;

    /// <summary>Bag of custom properties for this group.</summary>
    public ExtraProperties ExtraProperties { get; } = [];

    /// <summary>Gets/sets a key-value on the <see cref="ExtraProperties"/>.</summary>
    /// <param name="name">Name of the property</param>
    /// <returns>
    /// Returns the value in the <see cref="ExtraProperties"/> dictionary by given <paramref name="name"/>.
    /// Returns null if given <paramref name="name"/> is not present in the <see cref="ExtraProperties"/> dictionary.
    /// </returns>
    public object? this[string name]
    {
        get => ExtraProperties.GetOrDefault(name);
        set => ExtraProperties[name] = value;
    }

    /// <summary>Adds a top-level feature to this group.</summary>
    /// <typeparam name="T">The type of the value.</typeparam>
    /// <param name="feature">The key, which gives the definition its name.</param>
    /// <param name="defaultValue">
    /// The value a read returns when no provider holds one. Only a nullable <typeparamref name="T"/> can have none.
    /// </param>
    /// <param name="options">The optional metadata.</param>
    /// <returns>The newly created <see cref="FeatureDefinition"/> added to this group.</returns>
    /// <exception cref="ArgumentNullException"><paramref name="feature"/> is <see langword="null"/>.</exception>
    public FeatureDefinition AddChild<T>(
        Feature<T> feature,
        T defaultValue,
        FeatureDefinitionCreateOptions? options = null
    )
    {
        var definition = FeatureDefinition.Create(feature, defaultValue, options, _storageJsonOptions);
        _features.Add(definition);

        return definition;
    }

    /// <summary>
    /// Returns a flat list of every <see cref="FeatureDefinition"/> in this group, including all nested children,
    /// in depth-first order.
    /// </summary>
    /// <returns>A flat list containing every feature and its descendants.</returns>
    public List<FeatureDefinition> GetFlatFeatures()
    {
        var list = new List<FeatureDefinition>();

        foreach (var feature in _features)
        {
            addFeatureToListRecursively(list, feature);
        }

        return list;

        static void addFeatureToListRecursively(List<FeatureDefinition> list, FeatureDefinition feature)
        {
            list.Add(feature);

            foreach (var child in feature.Children)
            {
                addFeatureToListRecursively(list, child);
            }
        }
    }

    /// <inheritdoc/>
    public override string ToString()
    {
        return $"[{nameof(FeatureGroupDefinition)} {Name}]";
    }
}
