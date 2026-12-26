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

        // Types bound to one section share it, so the options of each are valid there.
        var sections = serviceProvider
            .GetServices<OptionsConfigurationSection>()
            .ToLookup(section => section.Path, StringComparer.OrdinalIgnoreCase);

        foreach (var bound in sections)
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
            // The keys of a collection are its items, not options.
            var itemTypes = types.Select(_GetItemType).OfType<Type>().ToList();

            if (itemTypes.Count > 0)
            {
                foreach (var item in section.GetChildren())
                {
                    addUnknownKeys(item, itemTypes);
                }

                return;
            }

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
                    addUnknownKeys(child, [.. declared, .. sections[child.Path].Select(inner => inner.OptionsType)]);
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
        Justification = "Trimming removes only the options that no code reads, and a NativeAOT host does not run this check."
    )]
    private static Type? _FindOptionType(Type type, string key)
    {
        var option = Array.Find(type.GetProperties(BindingFlags.Public | BindingFlags.Instance), property =>
            string.Equals(
                property.GetCustomAttribute<ConfigurationKeyNameAttribute>()?.Name ?? property.Name,
                key,
                StringComparison.OrdinalIgnoreCase
            )
        );

        if (option is null)
        {
            return null;
        }

        // The binder needs a public setter for a plain value, unless it passes the value to the constructor.
        return
            option.SetMethod is not { IsPublic: true }
            && (option.PropertyType.IsValueType || option.PropertyType == typeof(string))
            && type.GetConstructor(Type.EmptyTypes) is not null
            ? null
            : Nullable.GetUnderlyingType(option.PropertyType) ?? option.PropertyType;
    }

    private static Type? _GetItemType(Type type)
    {
        return type.IsAssignableTo(typeof(IEnumerable))
            ? type.GetElementType() ?? type.GenericTypeArguments.LastOrDefault() ?? typeof(object)
            : null;
    }

    private static string? _GetProduct(Type type)
    {
        return type.Assembly.GetCustomAttribute<AssemblyProductAttribute>()?.Product;
    }
}
