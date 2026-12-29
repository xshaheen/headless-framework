// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.Loader;
using Headless.Checks;

namespace Headless.Reflection;

/// <summary>
/// Helpers for discovering, loading, scanning, and invoking members on assemblies.
/// </summary>
public static class AssemblyHelper
{
    /// <summary>
    /// Determines whether an assembly full name belongs to the <c>System.*</c> or <c>Microsoft.*</c> namespaces.
    /// </summary>
    /// <param name="assemblyFullName">The assembly full name to inspect. May be <see langword="null"/>.</param>
    /// <returns>
    /// <see langword="true"/> if <paramref name="assemblyFullName"/> is non-<see langword="null"/> and starts with
    /// <c>System.</c> or <c>Microsoft.</c>; otherwise <see langword="false"/>.
    /// </returns>
    public static bool IsSystemAssemblyName(string? assemblyFullName)
    {
        return assemblyFullName is not null
            && (
                assemblyFullName.StartsWith("System.", StringComparison.Ordinal)
                || assemblyFullName.StartsWith("Microsoft.", StringComparison.Ordinal)
            );
    }

    #region Get Assemblies From Folder

    /// <summary>
    /// Loads every <c>.dll</c> and <c>.exe</c> file found under the given folder into the default load context.
    /// </summary>
    /// <remarks>
    /// Use only with trusted, application-owned folders. Every matching managed assembly is loaded into the default
    /// load context, and later reflection over those assemblies can execute code from them.
    /// </remarks>
    /// <param name="folderPath">The folder to search for assembly files.</param>
    /// <param name="searchOption">Whether to search only the top directory or recurse into subdirectories.</param>
    /// <returns>The list of loaded assemblies.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="folderPath"/> is an invalid path (for example contains invalid characters).</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="folderPath"/> is <see langword="null"/>.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="folderPath"/> does not exist.</exception>
    /// <exception cref="BadImageFormatException">Thrown when a discovered file is not a valid managed assembly.</exception>
    /// <exception cref="FileLoadException">Thrown when a discovered assembly file is found but cannot be loaded.</exception>
    [RequiresUnreferencedCode("Loading assemblies from path might load types that cannot be statically analyzed.")]
    public static IReadOnlyList<Assembly> LoadAssemblies(string folderPath, SearchOption searchOption)
    {
        return
        [
            .. GetAssemblyFiles(folderPath, searchOption)
                .Select(path => AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(path))),
        ];
    }

    /// <summary>
    /// Enumerates the <c>.dll</c> and <c>.exe</c> file paths found under the given folder.
    /// </summary>
    /// <param name="folderPath">The folder to search.</param>
    /// <param name="searchOption">Whether to search only the top directory or recurse into subdirectories.</param>
    /// <returns>The matching assembly file paths.</returns>
    /// <exception cref="ArgumentException">Thrown when <paramref name="folderPath"/> is an invalid path (for example contains invalid characters).</exception>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="folderPath"/> is <see langword="null"/>.</exception>
    /// <exception cref="DirectoryNotFoundException">Thrown when <paramref name="folderPath"/> does not exist.</exception>
    public static IEnumerable<string> GetAssemblyFiles(string folderPath, SearchOption searchOption)
    {
        return Directory
            .EnumerateFiles(folderPath, "*.*", searchOption)
            .Where(s =>
                s.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                || s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            );
    }

    #endregion

    #region Get Domain Assemblies

    /// <summary>
    /// Scans the assemblies currently loaded into <see cref="AppDomain.CurrentDomain"/> and breadth-first walks their
    /// referenced assemblies (loading references on demand), returning the assemblies accepted by
    /// <paramref name="acceptPredicate"/>. References rejected by <paramref name="excludePredicate"/> are not traversed,
    /// and references that fail to load are skipped.
    /// </summary>
    /// <param name="acceptPredicate">Predicate selecting which assemblies to include in the result.</param>
    /// <param name="excludePredicate">Predicate, evaluated against an assembly full name, selecting which assemblies (and their references) to skip.</param>
    /// <returns>The set of accepted assemblies.</returns>
    [RequiresUnreferencedCode("Assembly scanning is not compatible with trimming.")]
    public static HashSet<Assembly> GetCurrentAssemblies(
        Func<Assembly, bool> acceptPredicate,
        Func<string, bool> excludePredicate
    )
    {
        var currentlyLoadedAssemblies = AppDomain.CurrentDomain.GetAssemblies();

        var excluded = new List<Assembly>();
        var included = new List<Assembly>();

        foreach (var assembly in currentlyLoadedAssemblies)
        {
            (assembly.FullName is null || excludePredicate(assembly.FullName) ? excluded : included).Add(assembly);
        }

        // Put all the exclude assemblies as checked (dynamic assemblies with null FullName are already excluded above)
        HashSet<string> referencesCheckedNames = new(
            excluded.Select(a => a.FullName).Where(n => n is not null)!,
            StringComparer.Ordinal
        );
        Queue<Assembly> assembliesToCheck = new(included);
        HashSet<Assembly> acceptedAssemblies = [];

        while (assembliesToCheck.Count > 0)
        {
            var assembly = assembliesToCheck.Dequeue();

            if (acceptPredicate(assembly))
            {
                var added = acceptedAssemblies.Add(assembly);

                if (!added)
                {
                    continue; // Already processed
                }
            }

            // Check all the references of the assembly
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (referencesCheckedNames.Contains(reference.FullName) || excludePredicate(reference.FullName))
                {
                    continue;
                }

                // Mark as visited before attempting to load so a load failure doesn't cause
                // repeated retry attempts in subsequent BFS iterations.
                referencesCheckedNames.Add(reference.FullName);

                Assembly loadedAssembly;

                try
                {
                    loadedAssembly = Assembly.Load(reference);
                }
                catch (Exception ex) when (ex is FileNotFoundException or BadImageFormatException or FileLoadException)
                {
                    // Reference is unavailable or invalid — skip and continue the BFS.
                    continue;
                }

                assembliesToCheck.Enqueue(loadedAssembly);
            }
        }

        return acceptedAssemblies;
    }

    #endregion

    #region Invoke Static Methods

    /// <summary>
    /// For each assembly, finds public types whose name equals <paramref name="typeName"/> and invokes their public
    /// static method named <paramref name="methodName"/> with the supplied <paramref name="parameters"/>.
    /// </summary>
    /// <remarks>
    /// Use only with trusted assemblies. Invoking a public static method executes code from the target assembly.
    /// </remarks>
    /// <param name="assemblies">The assemblies to scan.</param>
    /// <param name="typeName">The exact (case-sensitive) name of the type whose static method is invoked.</param>
    /// <param name="methodName">The name of the public static method to invoke. Missing methods are skipped.</param>
    /// <param name="parameters">The arguments passed to each invoked method.</param>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when an invoked method throws; the original exception is available via the inner exception.</exception>
    [RequiresUnreferencedCode("Invokes methods by name using reflection, which is not compatible with trimming.")]
    public static void InvokeAllStaticMethods(
        this IEnumerable<Assembly> assemblies,
        string typeName,
        string methodName,
        params object?[]? parameters
    )
    {
        Argument.IsNotNull(assemblies);

        foreach (var assembly in assemblies)
        {
            InvokeAllStaticMethods(assembly, typeName, methodName, parameters);
        }
    }

    /// <summary>
    /// Finds publicly visible types in the assembly whose name equals <paramref name="typeName"/> and invokes their
    /// public static method named <paramref name="methodName"/> matching <paramref name="parameters"/>. Dynamic
    /// assemblies and unloadable types are skipped.
    /// </summary>
    /// <remarks>
    /// Use only with trusted assemblies. Invoking a public static method executes code from the target assembly.
    /// </remarks>
    /// <param name="assembly">The assembly to scan.</param>
    /// <param name="typeName">The exact (case-sensitive) name of the type whose static method is invoked.</param>
    /// <param name="methodName">The name of the public static method to invoke. Missing methods are skipped.</param>
    /// <param name="parameters">The arguments passed to each invoked method.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="assembly"/> is <see langword="null"/>.</exception>
    /// <exception cref="System.Reflection.TargetInvocationException">Thrown when an invoked method throws; the original exception is available via the inner exception.</exception>
    [RequiresUnreferencedCode("Invokes methods by name using reflection, which is not compatible with trimming.")]
    public static void InvokeAllStaticMethods(
        this Assembly assembly,
        string typeName,
        string methodName,
        params object?[]? parameters
    )
    {
        Argument.IsNotNull(assembly);

        if (assembly.IsDynamic)
        {
            return;
        }

        const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;

        foreach (var type in assembly.GetLoadableTypes())
        {
            if (
                !type.IsVisible
                || type.ContainsGenericParameters
                || !string.Equals(type.Name, typeName, StringComparison.Ordinal)
            )
            {
                continue;
            }

            var candidates = type.GetMethods(flags)
                .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
                .ToArray();

            if (candidates.Length == 0)
            {
                continue;
            }

            var args = parameters is null ? [] : (object?[])parameters.Clone();
            MethodBase selected;

            try
            {
                selected = Type.DefaultBinder.BindToMethod(
                    flags,
                    candidates,
                    ref args,
                    modifiers: null,
                    culture: null,
                    names: null,
                    out _
                );
            }
            catch (MissingMethodException)
            {
                // No overload matches the supplied parameters; skip this type just as missing methods are skipped.
                continue;
            }

            selected.Invoke(obj: null, args);
        }
    }

    #endregion
}
