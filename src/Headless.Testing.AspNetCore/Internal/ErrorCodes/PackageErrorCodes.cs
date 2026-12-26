// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Primitives;

namespace Headless.Testing.AspNetCore.Internal.ErrorCodes;

/// <summary>
/// Knows the codes of the catalogs that packages bring. An endpoint may declare one the application never creates,
/// because the package answers it.
/// </summary>
internal static class PackageErrorCodes
{
    private static readonly Lazy<ILookup<string, Assembly>> _Codes = new(() =>
        _Assemblies()
            .SelectMany(static x => CodeAssembly.Of(x).Errors.Select(entry => (entry.Code, Assembly: x)))
            .ToLookup(static x => x.Code, static x => x.Assembly, StringComparer.Ordinal)
    );

    /// <summary>Whether a catalog outside <paramref name="named"/>, and none inside it, has the code.</summary>
    public static bool Contains(string code, HashSet<Assembly> named)
    {
        var assemblies = _Codes.Value[code].ToArray();

        return assemblies.Length > 0 && !assemblies.Any(named.Contains);
    }

    // The compiler copies a code constant into the code that names it, so nothing else may have loaded its package yet.
    private static HashSet<Assembly> _Assemblies()
    {
        HashSet<Assembly> assemblies = [.. AppDomain.CurrentDomain.GetAssemblies()];

        foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "Headless.*.dll"))
        {
            try
            {
                assemblies.Add(Assembly.Load(AssemblyName.GetAssemblyName(path)));
            }
            catch (Exception exception) when (exception is BadImageFormatException or IOException)
            {
                // A file that is no managed assembly, or that lacks a dependency, brings no catalog.
            }
        }

        return assemblies;
    }
}
