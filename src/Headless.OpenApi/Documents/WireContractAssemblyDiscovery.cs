// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using Headless.Reflection;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Headless.OpenApi;

/// <summary>
/// Discovers the assemblies that contribute to <c>x-headless-error-codes</c> and <c>x-headless-message-codes</c> from
/// the host's static dependency graph instead of <see cref="AppDomain.CurrentDomain"/>, so the table is independent of
/// runtime assembly load order and excludes unrelated third-party libraries.
/// </summary>
internal static class WireContractAssemblyDiscovery
{
    private const string _PrimitivesPackageName = "Headless.Primitives";

    public static (
        IReadOnlyList<Assembly> CatalogAssemblies,
        IReadOnlyList<Assembly> ErrorCodeClassAssemblies
    ) Discover(
        IServiceProvider applicationServices,
        IReadOnlyList<ApiDescriptionGroup> descriptionGroups,
        IEnumerable<Assembly> configuredAssemblies
    )
    {
        var catalogAssemblies = new HashSet<Assembly>();
        var errorCodeClassAssemblies = new HashSet<Assembly>();

        var rootAssembly = _ResolveRootAssembly(applicationServices);

        if (rootAssembly is { IsDynamic: false })
        {
            catalogAssemblies.Add(rootAssembly);
            errorCodeClassAssemblies.Add(rootAssembly);
        }

        _AddApplicationParts(applicationServices, catalogAssemblies, errorCodeClassAssemblies);
        _AddEndpointAssemblies(descriptionGroups, catalogAssemblies, errorCodeClassAssemblies);

        foreach (var assembly in configuredAssemblies)
        {
            if (assembly is { IsDynamic: false })
            {
                catalogAssemblies.Add(assembly);
                errorCodeClassAssemblies.Add(assembly);
            }
        }

        var depsPath = _FindDepsFilePath(rootAssembly);
        var loadContext = rootAssembly is not null
            ? AssemblyLoadContext.GetLoadContext(rootAssembly) ?? AssemblyLoadContext.Default
            : AssemblyLoadContext.Default;

        if (
            depsPath is not null
            && TryReadDepsFile(depsPath, out var projectAssemblyNames, out var headlessPackageAssemblyNames)
        )
        {
            foreach (var assemblyName in projectAssemblyNames)
            {
                if (_TryLoadAssembly(loadContext, assemblyName) is { IsDynamic: false } assembly)
                {
                    catalogAssemblies.Add(assembly);
                    errorCodeClassAssemblies.Add(assembly);
                }
            }

            foreach (var assemblyName in headlessPackageAssemblyNames)
            {
                if (_TryLoadAssembly(loadContext, assemblyName) is { IsDynamic: false } assembly)
                {
                    catalogAssemblies.Add(assembly);
                }
            }
        }
        else
        {
            _AddReferencedCatalogAssemblies(loadContext, catalogAssemblies);
        }

        return ([.. catalogAssemblies], [.. errorCodeClassAssemblies]);
    }

    /// <summary>
    /// Parses a .NET <c>.deps.json</c> file into the application's project runtime assemblies and the runtime
    /// assemblies of packages that depend on <c>Headless.Primitives</c>.
    /// </summary>
    internal static bool TryReadDepsFile(
        string path,
        out IReadOnlyList<string> projectAssemblies,
        out IReadOnlyList<string> headlessPackageAssemblies
    )
    {
        projectAssemblies = [];
        headlessPackageAssemblies = [];

        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            return _ParseDepsDocument(document.RootElement, out projectAssemblies, out headlessPackageAssemblies);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static bool _ParseDepsDocument(
        JsonElement root,
        out IReadOnlyList<string> projectAssemblies,
        out IReadOnlyList<string> headlessPackageAssemblies
    )
    {
        projectAssemblies = [];
        headlessPackageAssemblies = [];

        if (
            !root.TryGetProperty("targets", out var targets)
            || targets.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("libraries", out var libraries)
            || libraries.ValueKind != JsonValueKind.Object
        )
        {
            return false;
        }

        if (!_TryGetRuntimeTarget(root, targets, out var target))
        {
            return false;
        }

        var libraryTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var library in libraries.EnumerateObject())
        {
            if (
                library.Value.ValueKind == JsonValueKind.Object
                && library.Value.TryGetProperty("type", out var typeElement)
                && typeElement.GetString() is { Length: > 0 } type
            )
            {
                libraryTypes[library.Name] = type;
            }
        }

        var entries = new List<DepsLibraryEntry>();
        var byName = new Dictionary<string, DepsLibraryEntry>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in target.EnumerateObject())
        {
            if (entry.Value.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var name = _LibraryName(entry.Name);
            libraryTypes.TryGetValue(entry.Name, out var type);

            var parsed = new DepsLibraryEntry(
                name,
                type,
                _ReadDependencies(entry.Value),
                _ReadRuntimeAssemblies(entry.Value)
            );
            entries.Add(parsed);
            byName.TryAdd(name, parsed);
        }

        var headlessMemo = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var visiting = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        bool dependsOnPrimitives(string name)
        {
            if (string.Equals(name, _PrimitivesPackageName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (headlessMemo.TryGetValue(name, out var cached))
            {
                return cached;
            }

            if (!visiting.Add(name))
            {
                return false;
            }

            var result = false;

            if (byName.TryGetValue(name, out var info))
            {
                foreach (var dependency in info.Dependencies)
                {
                    if (dependsOnPrimitives(dependency))
                    {
                        result = true;
                        break;
                    }
                }
            }

            visiting.Remove(name);
            headlessMemo[name] = result;

            return result;
        }

        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var headlessPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            if (entry.RuntimeAssemblies.Count == 0)
            {
                continue;
            }

            if (string.Equals(entry.Type, "project", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var assemblyName in entry.RuntimeAssemblies)
                {
                    projects.Add(assemblyName);
                }
            }
            else if (dependsOnPrimitives(entry.Name))
            {
                foreach (var assemblyName in entry.RuntimeAssemblies)
                {
                    headlessPackages.Add(assemblyName);
                }
            }
        }

        projectAssemblies = [.. projects];
        headlessPackageAssemblies = [.. headlessPackages];

        return true;
    }

    private static bool _TryGetRuntimeTarget(JsonElement root, JsonElement targets, out JsonElement target)
    {
        if (
            root.TryGetProperty("runtimeTarget", out var runtimeTarget)
            && runtimeTarget.ValueKind == JsonValueKind.Object
            && runtimeTarget.TryGetProperty("name", out var targetNameElement)
            && targetNameElement.GetString() is { Length: > 0 } targetName
            && targets.TryGetProperty(targetName, out target)
            && target.ValueKind == JsonValueKind.Object
        )
        {
            return true;
        }

        foreach (var candidate in targets.EnumerateObject())
        {
            if (candidate.Value.ValueKind == JsonValueKind.Object)
            {
                target = candidate.Value;
                return true;
            }
        }

        target = default;
        return false;
    }

    private static string _LibraryName(string key)
    {
        var slash = key.IndexOf('/', StringComparison.Ordinal);
        return slash >= 0 ? key[..slash] : key;
    }

    private static List<string> _ReadDependencies(JsonElement entry)
    {
        if (!entry.TryGetProperty("dependencies", out var deps) || deps.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var result = new List<string>();

        foreach (var dependency in deps.EnumerateObject())
        {
            result.Add(dependency.Name);
        }

        return result;
    }

    private static List<string> _ReadRuntimeAssemblies(JsonElement entry)
    {
        if (!entry.TryGetProperty("runtime", out var runtime) || runtime.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var result = new List<string>();

        foreach (var asset in runtime.EnumerateObject())
        {
            if (!asset.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var assemblyName = Path.GetFileNameWithoutExtension(asset.Name);

            if (!string.IsNullOrEmpty(assemblyName))
            {
                result.Add(assemblyName);
            }
        }

        return result;
    }

    private static Assembly? _ResolveRootAssembly(IServiceProvider applicationServices)
    {
        var applicationName = applicationServices.GetService<IHostEnvironment>()?.ApplicationName;

        if (
            !string.IsNullOrWhiteSpace(applicationName)
            && _TryLoadAssembly(AssemblyLoadContext.Default, applicationName) is { } appAssembly
        )
        {
            return appAssembly;
        }

        return Assembly.GetEntryAssembly();
    }

    private static void _AddApplicationParts(
        IServiceProvider applicationServices,
        HashSet<Assembly> catalogAssemblies,
        HashSet<Assembly> errorCodeClassAssemblies
    )
    {
        if (applicationServices.GetService<ApplicationPartManager>() is not { } partManager)
        {
            return;
        }

        foreach (var part in partManager.ApplicationParts.OfType<AssemblyPart>())
        {
            if (part.Assembly is { IsDynamic: false } assembly && !_IsSystemAssembly(assembly))
            {
                catalogAssemblies.Add(assembly);
                errorCodeClassAssemblies.Add(assembly);
            }
        }
    }

    private static void _AddEndpointAssemblies(
        IReadOnlyList<ApiDescriptionGroup> descriptionGroups,
        HashSet<Assembly> catalogAssemblies,
        HashSet<Assembly> errorCodeClassAssemblies
    )
    {
        foreach (var description in descriptionGroups.SelectMany(group => group.Items))
        {
            if (
                description.ActionDescriptor is ControllerActionDescriptor controller
                && controller.ControllerTypeInfo.Assembly is { IsDynamic: false } controllerAssembly
                && !_IsSystemAssembly(controllerAssembly)
            )
            {
                catalogAssemblies.Add(controllerAssembly);
                errorCodeClassAssemblies.Add(controllerAssembly);
            }

            foreach (var method in description.GetEndpointMetadata().OfType<MethodInfo>())
            {
                if (
                    method.DeclaringType?.Assembly is { IsDynamic: false } endpointAssembly
                    && !_IsSystemAssembly(endpointAssembly)
                )
                {
                    catalogAssemblies.Add(endpointAssembly);
                    errorCodeClassAssemblies.Add(endpointAssembly);
                }
            }
        }
    }

    private static string? _FindDepsFilePath(Assembly? rootAssembly)
    {
        if (rootAssembly is { IsDynamic: false } && !string.IsNullOrEmpty(rootAssembly.Location))
        {
            var besideAssembly = Path.ChangeExtension(rootAssembly.Location, ".deps.json");

            if (File.Exists(besideAssembly))
            {
                return besideAssembly;
            }
        }

        // APP_CONTEXT_DEPS_FILES belongs to the entry assembly; skip it when running under a test host whose
        // ApplicationName targets a different assembly (such as WebApplicationFactory<Program>).
        if (
            (rootAssembly is null || rootAssembly == Assembly.GetEntryAssembly())
            && AppContext.GetData("APP_CONTEXT_DEPS_FILES") is string depsFiles
        )
        {
            foreach (
                var candidate in depsFiles.Split(
                    ';',
                    StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
                )
            )
            {
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static void _AddReferencedCatalogAssemblies(
        AssemblyLoadContext loadContext,
        HashSet<Assembly> catalogAssemblies
    )
    {
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>();

        foreach (var assembly in catalogAssemblies)
        {
            if (assembly.GetName().Name is { Length: > 0 } name)
            {
                visited.Add(name);
            }

            queue.Enqueue(assembly);
        }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            foreach (var reference in current.GetReferencedAssemblies())
            {
                if (
                    string.IsNullOrEmpty(reference.Name)
                    || _IsSystemAssemblyName(reference.Name)
                    || !visited.Add(reference.Name)
                )
                {
                    continue;
                }

                if (_TryLoadAssembly(loadContext, reference) is { IsDynamic: false } loaded)
                {
                    catalogAssemblies.Add(loaded);
                    queue.Enqueue(loaded);
                }
            }
        }
    }

    private static Assembly? _TryLoadAssembly(AssemblyLoadContext loadContext, string assemblyName)
    {
        try
        {
            return loadContext.LoadFromAssemblyName(new AssemblyName(assemblyName));
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static Assembly? _TryLoadAssembly(AssemblyLoadContext loadContext, AssemblyName assemblyName)
    {
        try
        {
            return loadContext.LoadFromAssemblyName(assemblyName);
        }
        catch (Exception exception) when (exception is IOException or BadImageFormatException or ArgumentException)
        {
            return null;
        }
    }

    private static bool _IsSystemAssembly(Assembly assembly) => _IsSystemAssemblyName(assembly.GetName().Name);

    private static bool _IsSystemAssemblyName(string? name)
    {
        return string.IsNullOrEmpty(name)
            || AssemblyHelper.IsSystemAssemblyName(name)
            || string.Equals(name, "System", StringComparison.Ordinal)
            || string.Equals(name, "Microsoft", StringComparison.Ordinal)
            || string.Equals(name, "netstandard", StringComparison.Ordinal)
            || string.Equals(name, "mscorlib", StringComparison.Ordinal)
            || string.Equals(name, "WindowsBase", StringComparison.Ordinal);
    }

    private sealed record DepsLibraryEntry(
        string Name,
        string? Type,
        List<string> Dependencies,
        List<string> RuntimeAssemblies
    );
}
