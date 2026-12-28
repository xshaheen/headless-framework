// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text;
using Microsoft.Extensions.DependencyInjection;

namespace Headless.Hosting;

/// <summary>The keys of one family that one module declares. The container lists one entry for each module.</summary>
/// <typeparam name="TKey">The key type of the family, such as <c>Permission</c>.</typeparam>
internal sealed record DeclaredKeys<TKey>(DeclaredKey[] Keys)
    where TKey : class;

/// <summary>Finds the declared keys that nothing defines.</summary>
internal static class DeclaredKeysExtensions
{
    private const int _MaxSuggestions = 3;

    /// <summary>
    /// Says which declared keys are missing from <paramref name="definedNames"/> and which class to define each one in,
    /// or returns <see langword="null"/> when none is missing.
    /// </summary>
    /// <remarks>
    /// It reads the definitions it is given and nothing else, so it costs one pass over names that are already in memory.
    /// The providers are resolved only to write the message.
    /// </remarks>
    /// <typeparam name="TKey">The key type of the family.</typeparam>
    /// <typeparam name="TProvider">The contract of the classes that define the family.</typeparam>
    /// <param name="declared">The declared keys of every module.</param>
    /// <param name="definedNames">The names that are defined. It is not read when no module declares a key.</param>
    /// <param name="family">What one key names, in lower case, such as <c>permission</c>.</param>
    /// <param name="scopes">Creates the scope the providers are resolved from, because an application may scope them.</param>
    public static string? DescribeUndefined<TKey, TProvider>(
        this IEnumerable<DeclaredKeys<TKey>> declared,
        IEnumerable<string> definedNames,
        string family,
        IServiceScopeFactory scopes
    )
        where TKey : class
        where TProvider : class
    {
        HashSet<string>? defined = null;
        List<DeclaredKey>? undefined = null;

        foreach (var module in declared)
        {
            defined ??= definedNames.ToHashSet(StringComparer.Ordinal);

            foreach (var key in module.Keys)
            {
                if (!defined.Contains(key.Name))
                {
                    (undefined ??= []).Add(key);
                }
            }
        }

        return undefined is null ? null : _Describe<TProvider>(undefined, family, scopes);
    }

    private static string _Describe<TProvider>(List<DeclaredKey> undefined, string family, IServiceScopeFactory scopes)
        where TProvider : class
    {
        using var scope = scopes.CreateScope();

        var providers = scope
            .ServiceProvider.GetServices<TProvider>()
            .Select(static provider => _NameOf(provider.GetType()))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        var message = new StringBuilder("No definition provider defines ").Append(
            undefined.Count == 1
                ? $"a {family} that the code declares:"
                : $"{undefined.Count} {family}s that the code declares:"
        );

        foreach (var key in undefined.OrderBy(static key => key.Member, StringComparer.Ordinal))
        {
            message
                .Append(Environment.NewLine)
                .Append($"  - {key.Member} (\"{key.Name}\"): ")
                .Append(
                    providers.Count == 0
                        ? $"write a class that implements {typeof(TProvider).Name} and define it there."
                        : $"define it in {string.Join(" or ", _Nearest(providers, key.Member))}."
                );
        }

        return message
            .Append(Environment.NewLine)
            .Append(
                "  If another project defines it, add the module of that project to this host, or its definition provider when it has no module. If another application defines it, keep its keys in a project that this host does not reference, or store the definitions in the database. Delete a key that nothing uses."
            )
            .ToString();
    }

    /// <summary>The providers that share the most leading namespace and type names with the key.</summary>
    private static IEnumerable<string> _Nearest(List<string> providers, string member)
    {
        var path = member.Split('.');
        var nearest = providers
            .GroupBy(provider => _SharedSegments(provider.Split('.'), path))
            .MaxBy(static group => group.Key)!;

        return nearest.Take(_MaxSuggestions);
    }

    private static int _SharedSegments(string[] left, string[] right)
    {
        var count = 0;

        while (
            count < left.Length
            && count < right.Length
            && string.Equals(left[count], right[count], StringComparison.Ordinal)
        )
        {
            count++;
        }

        return count;
    }

    private static string _NameOf(Type type) => (type.FullName ?? type.Name).Replace('+', '.');
}
