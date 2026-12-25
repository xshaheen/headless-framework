// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Headless.ConfigurationSchema;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>One pass over the sections a host binds and over the <c>Headless</c> root.</summary>
internal sealed class UnknownConfigurationKeyScan
{
    // src/Directory.Build.props gives every Headless package this product.
    private const string _HeadlessProduct = "Headless Framework";

    private readonly IConfiguration _configuration;
    private readonly List<BoundConfigurationSection> _boundSections;
    private readonly HashSet<string> _sectionPaths;
    private readonly HashSet<string> _parentPaths = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly SortedDictionary<string, string> _problems = [with(StringComparer.OrdinalIgnoreCase)];

    public UnknownConfigurationKeyScan(IConfiguration configuration, List<BoundConfigurationSection> boundSections)
    {
        _configuration = configuration;
        _boundSections = boundSections;
        _sectionPaths = new(
            KnownConfigurationSections.Paths.Concat(boundSections.Select(bound => bound.Path)),
            StringComparer.OrdinalIgnoreCase
        );

        foreach (var path in _sectionPaths)
        {
            for (
                var parent = ConfigurationPath.GetParentPath(path);
                parent is not null;
                parent = ConfigurationPath.GetParentPath(parent)
            )
            {
                _parentPaths.Add(parent);
            }
        }
    }

    /// <summary>Returns one message per unknown key or section, ordered by path.</summary>
    public IReadOnlyCollection<string> Run()
    {
        foreach (var group in _boundSections.GroupBy(bound => bound.Path, StringComparer.OrdinalIgnoreCase))
        {
            // An application may bind its own options through the same helpers, and its keys are its own business. When
            // it binds them beside a Headless type, the types share the section and the keys of each are valid.
            var types = group.Select(bound => bound.OptionsType).OfType<Type>().Distinct().ToList();

            if (!types.Exists(_IsHeadless) || group.Any(bound => bound.OptionsType is null))
            {
                continue;
            }

            var allowsNamedSections = types.Exists(type => _AllowsNamedSections(type, group.Key));

            foreach (var bound in group)
            {
                _CheckChildren(bound.Section ?? _configuration.GetSection(bound.Path), types, allowsNamedSections);
            }
        }

        // A host that binds the whole root to one type has declared the root's keys itself.
        if (!_sectionPaths.Contains(KnownConfigurationSections.Root))
        {
            _CheckChildren(_configuration.GetSection(KnownConfigurationSections.Root), types: []);
        }

        return _problems.Values;
    }

    private void _CheckChildren(IConfigurationSection section, List<Type> types, bool allowsNamedSections = false)
    {
        foreach (var child in section.GetChildren())
        {
            // A section of its own is checked against the types bound to it.
            if (_sectionPaths.Contains(child.Path))
            {
                _CheckNestedSections(child);

                continue;
            }

            var declared = _FindDeclaredTypes(types, child.Key);

            if (declared.Exists(_IsKnownOnlyAtRunTime))
            {
                continue;
            }

            // A named instance has the keys of the section around it, and may have the name of an option that takes one
            // value. JSON gives an empty instance no children and no value.
            if (
                allowsNamedSections
                && declared.TrueForAll(_IsScalar)
                && (child.Value is null || child.GetChildren().Any())
            )
            {
                _CheckChildren(child, types);
            }
            else if (declared.Count > 0 || _parentPaths.Contains(child.Path))
            {
                _CheckChildren(child, declared);
            }
            else
            {
                _Report(section, child, types);
            }
        }
    }

    /// <summary>Reports a misspelled section inside one that this host does not bind.</summary>
    /// <remarks>
    /// The options of such a section are left alone. The host may not register the package that reads them, which is no
    /// mistake, because hosts share configuration files.
    /// </remarks>
    private void _CheckNestedSections(IConfigurationSection section)
    {
        // Only the checked-in list says which sections hold others. A path this host binds may be a named instance, and
        // its siblings may belong to a host that shares the file.
        if (
            _boundSections.Exists(bound => string.Equals(bound.Path, section.Path, StringComparison.OrdinalIgnoreCase))
            || !Array.Exists(KnownConfigurationSections.Paths, path => _GetSegmentBelow(section.Path, path) is not null)
            || _PassesUnbound(section)
        )
        {
            return;
        }

        foreach (var child in section.GetChildren())
        {
            if (_sectionPaths.Contains(child.Path) || _parentPaths.Contains(child.Path))
            {
                _CheckNestedSections(child);
            }
            else if (child.GetChildren().Any() && !_PassesUnbound(child))
            {
                _Report(section, child, types: []);
            }
        }
    }

    private static bool _PassesUnbound(IConfigurationSection section)
    {
        return KnownConfigurationSections.PassedWhenUnbound.Contains(section.Path, StringComparer.OrdinalIgnoreCase);
    }

    private void _Report(IConfigurationSection section, IConfigurationSection child, List<Type> types)
    {
        var candidates = types
            .SelectMany(_GetDeclaredKeys)
            .Select(declared => declared.Key)
            .Concat(_sectionPaths.Select(path => _GetSegmentBelow(section.Path, path)).OfType<string>());

        // A key with children has no value of its own, so the first value below it names the source.
        var leaf = child;

        while (leaf.Value is null && leaf.GetChildren().FirstOrDefault() is { } first)
        {
            leaf = first;
        }

        var source = OptionsConfigurationKeyFormatter.DescribeSource(
            leaf.Path,
            leaf,
            _configuration as IConfigurationRoot
        );

        var kind = types.Count > 0 ? "option" : "section";
        var origin = source is null ? string.Empty : $" ({source})";
        var hint = _FindNearest(child.Key, candidates) is { } nearest ? $" Did you mean \"{nearest}\"?" : string.Empty;

        _problems[child.Path] = $"{section.Path} has no {kind} \"{child.Key}\"{origin}.{hint}";
    }

    /// <summary>
    /// The type of the value each of <paramref name="types"/> reads from <paramref name="key"/>; empty when none does.
    /// </summary>
    private static List<Type> _FindDeclaredTypes(List<Type> types, string key)
    {
        var declared = new List<Type>();

        foreach (var type in types)
        {
            // The key of a dictionary entry and the index of a list item are free.
            if (_GetElementType(type) is { } elementType)
            {
                declared.Add(elementType);

                continue;
            }

            declared.AddRange(
                _GetDeclaredKeys(type)
                    .Where(option => string.Equals(option.Key, key, StringComparison.OrdinalIgnoreCase))
                    .Select(option => option.Type)
            );
        }

        return declared.ConvertAll(type => Nullable.GetUnderlyingType(type) ?? type);
    }

    /// <summary>Whether <paramref name="type"/> binds from one value, so no key stands below it.</summary>
    private static bool _IsScalar(Type type)
    {
        return type.IsEnum
            || type == typeof(string)
            || type == typeof(Uri)
            || type == typeof(Version)
            || (type.IsValueType && _IsSystem(type));
    }

    /// <summary>Whether the object that receives the keys below <paramref name="type"/> has a type known only at run time.</summary>
    private static bool _IsKnownOnlyAtRunTime(Type type)
    {
        return !_IsScalar(type)
            && _GetElementType(type) is null
            && (type.IsAbstract || _IsSystem(type) || typeof(IConfiguration).IsAssignableFrom(type));
    }

    private static bool _IsSystem(Type type) => string.Equals(type.Namespace, nameof(System), StringComparison.Ordinal);

    /// <summary>The type of a dictionary's values or a collection's items, chosen as the configuration binder does.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = _TrimmingJustification)]
    private static Type? _GetElementType(Type type)
    {
        if (type.IsArray)
        {
            return type.GetElementType();
        }

        var interfaces = type.IsInterface ? type.GetInterfaces().Prepend(type) : type.GetInterfaces();
        Type? itemType = null;

        foreach (var contract in interfaces.Where(contract => contract.IsGenericType))
        {
            var definition = contract.GetGenericTypeDefinition();

            if (definition == typeof(IDictionary<,>) || definition == typeof(IReadOnlyDictionary<,>))
            {
                return contract.GetGenericArguments()[1];
            }

            // The binder adds to a class only through ICollection<T>, but fills any property declared as a sequence.
            if (definition == typeof(ICollection<>) || (type.IsInterface && definition == typeof(IEnumerable<>)))
            {
                itemType = contract.GetGenericArguments()[0];
            }
        }

        return itemType;
    }

    /// <summary>The keys the configuration binder reads for <paramref name="type"/>, each with the type of its value.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = _TrimmingJustification)]
    private static IEnumerable<(string Key, Type Type)> _GetDeclaredKeys(Type type)
    {
        if (_IsScalar(type))
        {
            yield break;
        }

        var properties = type.GetProperties(BindingFlags.Public | BindingFlags.Instance);

        foreach (var property in properties)
        {
            if (property.GetMethod is not { IsPublic: true } || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            // Without a public setter the binder can only fill the object the property already holds.
            if (property.SetMethod is not { IsPublic: true } && !_CanFillInPlace(property.PropertyType))
            {
                continue;
            }

            var name = property.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name;

            if (string.IsNullOrEmpty(name))
            {
                yield return (property.Name, property.PropertyType);
            }
            else if (name.Split(ConfigurationPath.KeyDelimiter) is [var section, _, ..])
            {
                // The key is deeper than one level, and nothing here follows it further.
                yield return (section, typeof(object));
            }
            else
            {
                yield return (name, property.PropertyType);
            }
        }

        // The binder passes the keys to a constructor when the type has none without parameters. A value type always has
        // one, though reflection does not list it.
        if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
        {
            foreach (var parameter in type.GetConstructors().SelectMany(constructor => constructor.GetParameters()))
            {
                // A message names the property, because that is the name the documentation uses.
                var property = Array.Find(properties, property =>
                    string.Equals(property.Name, parameter.Name, StringComparison.OrdinalIgnoreCase)
                );

                yield return (property?.Name ?? parameter.Name ?? string.Empty, parameter.ParameterType);
            }
        }
    }

    /// <summary>Whether the binder can write to the object a property of <paramref name="type"/> already holds.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = _TrimmingJustification)]
    private static bool _CanFillInPlace(Type type)
    {
        if (type.IsValueType || type.IsArray || _IsScalar(type))
        {
            return false;
        }

        // It replaces the value of a collection interface that has no Add, which needs a setter.
        return !type.IsInterface
            || _GetElementType(type) is null
            || type.GetInterfaces()
                .Prepend(type)
                .Any(contract =>
                    contract.IsGenericType && contract.GetGenericTypeDefinition() == typeof(ICollection<>)
                );
    }

    private const string _TrimmingJustification =
        "A bound options type keeps its properties through the annotation on its tracked section. The configuration "
        + "binder reads nested types through the same reflection, so a property trimming removes is not bound either.";

    private static bool _IsHeadless(Type type)
    {
        var product = type.Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;

        return string.Equals(product, _HeadlessProduct, StringComparison.Ordinal);
    }

    /// <summary>
    /// Whether the section at <paramref name="path"/> may hold named instances of <paramref name="type"/>. A section
    /// below the type's own is such an instance and holds no further ones.
    /// </summary>
    private static bool _AllowsNamedSections(Type type, string path)
    {
        return type.GetCustomAttributes<ConfigurationSchemaAttribute>()
            .Any(schema => schema.AllowNamedSections && _GetSegmentBelow(schema.Path, path) is null);
    }

    /// <summary>The next segment of <paramref name="path"/> after <paramref name="parent"/>, when it is below it.</summary>
    private static string? _GetSegmentBelow(string parent, string path)
    {
        if (
            path.Length <= parent.Length
            || path[parent.Length] != ConfigurationPath.KeyDelimiter[0]
            || !path.StartsWith(parent, StringComparison.OrdinalIgnoreCase)
        )
        {
            return null;
        }

        return path[(parent.Length + 1)..].Split(ConfigurationPath.KeyDelimiter)[0];
    }

    /// <summary>The candidate with the fewest edits from <paramref name="key"/>, when at most a third of it changes.</summary>
    private static string? _FindNearest(string key, IEnumerable<string> candidates)
    {
        return candidates
            .Select(candidate => (Name: candidate, Distance: _CountEdits(key, candidate)))
            .Where(candidate => candidate.Distance <= Math.Max(1, key.Length / 3))
            .OrderBy(candidate => candidate.Distance)
            .ThenBy(candidate => candidate.Name, StringComparer.Ordinal)
            .Select(candidate => candidate.Name)
            .FirstOrDefault();
    }

    /// <summary>The Levenshtein distance between two names, ignoring case.</summary>
    private static int _CountEdits(string left, string right)
    {
        var distances = Enumerable.Range(0, right.Length + 1).ToArray();

        for (var i = 1; i <= left.Length; i++)
        {
            var diagonal = distances[0];
            distances[0] = i;

            for (var j = 1; j <= right.Length; j++)
            {
                var substitution =
                    diagonal + (char.ToUpperInvariant(left[i - 1]) == char.ToUpperInvariant(right[j - 1]) ? 0 : 1);
                diagonal = distances[j];
                distances[j] = Math.Min(substitution, Math.Min(distances[j], distances[j - 1]) + 1);
            }
        }

        return distances[right.Length];
    }
}
