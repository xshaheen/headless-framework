// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Hosting;

/// <summary>The options whose startup validation runs <see cref="UnknownConfigurationKeyValidator"/>. Holds no setting.</summary>
internal sealed class UnknownConfigurationKeyOptions;

/// <summary>
/// Stops the host when a section it binds to Headless options sets an option those options do not have, because the
/// configuration binder ignores such a key silently.
/// </summary>
/// <remarks>
/// An unknown name with keys of its own passes: it can be the section of another package or a named instance, and hosts
/// share configuration files.
/// </remarks>
internal sealed class UnknownConfigurationKeyValidator(IServiceProvider serviceProvider)
    : IValidateOptions<UnknownConfigurationKeyOptions>
{
    // Every Headless package carries the same product name.
    private static readonly string? _HeadlessProduct = _GetProduct(typeof(UnknownConfigurationKeyOptions));

    public ValidateOptionsResult Validate(string? name, UnknownConfigurationKeyOptions options)
    {
        var configuration = serviceProvider.GetService<IConfiguration>();
        var problems = new List<string>();

        var sections = serviceProvider.GetServices<OptionsConfigurationSection>();

        // Types bound to one section share it, so the options of each are valid there.
        foreach (var bound in sections.GroupBy(section => section.Path, StringComparer.OrdinalIgnoreCase))
        {
            if ((bound.First().Section ?? configuration?.GetSection(bound.Key)) is { } root)
            {
                addUnknownKeys(root, [.. bound.Select(section => section.OptionsType)]);
            }
        }

        // The options bound to a section can hold the ones bound to a section inside it.
        return problems.Count == 0
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(problems.Distinct(StringComparer.Ordinal));

        void addUnknownKeys(IConfigurationSection section, List<Type> types)
        {
            // An application's own options, and plain values, are not ours to check.
            if (!types.Exists(type => string.Equals(_GetProduct(type), _HeadlessProduct, StringComparison.Ordinal)))
            {
                return;
            }

            foreach (var child in section.GetChildren())
            {
                var declared = types.Select(type => _FindOptionType(type, child.Key)).OfType<Type>().ToList();

                if (declared.Count > 0)
                {
                    addUnknownKeys(child, declared);

                    var itemTypes = declared.Select(_GetItemType).OfType<Type>().ToList();

                    foreach (var item in child.GetChildren())
                    {
                        addUnknownKeys(item, itemTypes);
                    }
                }
                // Neither another package's section nor a named instance has an item 0, so that one is a list.
                else if (child.Value is not null || child.GetSection("0").Exists())
                {
                    var source = OptionsConfigurationKeyFormatter.DescribeProvenance(
                        child.Path,
                        child.Key,
                        section,
                        configuration as IConfigurationRoot
                    );

                    problems.Add(
                        $"{section.Path} has no option \"{child.Key}\"{(source is null ? "" : $" ({source})")}."
                    );
                }
            }
        }
    }

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070",
        Justification = "The binder finds the same properties by reflection, so it does not read an option that trimming removed either."
    )]
    private static Type? _FindOptionType(Type type, string key)
    {
        var option = Array.Find(type.GetProperties(), property =>
            string.Equals(
                property.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name ?? property.Name,
                key,
                StringComparison.OrdinalIgnoreCase
            )
        );

        return option is null ? null : Nullable.GetUnderlyingType(option.PropertyType) ?? option.PropertyType;
    }

    private static Type? _GetItemType(Type type)
    {
        return type.IsArray ? type.GetElementType()
            : type.IsAssignableTo(typeof(IEnumerable)) ? type.GenericTypeArguments.LastOrDefault()
            : null;
    }

    private static string? _GetProduct(Type type)
    {
        return type.Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
    }
}
