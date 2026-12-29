// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Globalization;
using System.Reflection;
using System.Runtime.Loader;

namespace Headless.ConfigurationSchema.Generator;

internal sealed class DefaultValueExtractor : IDisposable
{
    private static readonly IReadOnlyDictionary<string, object?> _Empty = new Dictionary<string, object?>(
        StringComparer.Ordinal
    );

    private readonly string _inputAssemblyPath;
    private readonly Dictionary<string, string> _runtimeAssemblyPaths;
    private readonly SchemaAssemblyLoadContext _loadContext;
    private readonly Dictionary<string, IReadOnlyDictionary<string, object?>> _cache = [with(StringComparer.Ordinal)];
    private Assembly? _inputAssembly;
    private bool _inputLoadAttempted;

    public DefaultValueExtractor(
        string inputAssemblyPath,
        IReadOnlyList<string> runtimeReferencePaths,
        IReadOnlyList<string>? fallbackReferencePaths = null
    )
    {
        _inputAssemblyPath = Path.GetFullPath(inputAssemblyPath);
        _runtimeAssemblyPaths = [with(StringComparer.OrdinalIgnoreCase)];

        foreach (var path in runtimeReferencePaths)
        {
            _IndexAssemblyPath(path, skipRefAssemblies: false);
        }

        var inputDir = Path.GetDirectoryName(_inputAssemblyPath);
        if (!string.IsNullOrEmpty(inputDir) && Directory.Exists(inputDir))
        {
            foreach (var dll in Directory.EnumerateFiles(inputDir, "*.dll"))
            {
                _IndexAssemblyPath(dll, skipRefAssemblies: false);
            }
        }

        _IndexSharedFrameworkAssemblies("Microsoft.AspNetCore.App");

        if (fallbackReferencePaths is not null)
        {
            foreach (var path in fallbackReferencePaths)
            {
                _IndexAssemblyPath(path, skipRefAssemblies: true);
            }
        }

        _loadContext = new SchemaAssemblyLoadContext(_runtimeAssemblyPaths);
    }

    public IReadOnlyDictionary<string, object?> GetPropertyDefaults(string metadataTypeName, string assemblyName)
    {
        var cacheKey = $"{assemblyName}::{metadataTypeName}";
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var result = _ExtractDefaults(metadataTypeName, assemblyName);
        _cache[cacheKey] = result;
        return result;
    }

    public void Dispose()
    {
        _cache.Clear();
        _inputAssembly = null;
        _loadContext.Unload();
    }

    private void _IndexAssemblyPath(string? path, bool skipRefAssemblies)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return;
        }

        var fullPath = Path.GetFullPath(path);
        if (!fullPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (skipRefAssemblies && _IsReferenceAssemblyPath(fullPath))
        {
            return;
        }

        var simpleName = Path.GetFileNameWithoutExtension(fullPath);
        if (!string.IsNullOrEmpty(simpleName))
        {
            _runtimeAssemblyPaths.TryAdd(simpleName, fullPath);
        }
    }

    private static bool _IsReferenceAssemblyPath(string fullPath)
    {
        var normalized = fullPath.Replace('\\', '/');
        return normalized.Contains("/ref/", StringComparison.OrdinalIgnoreCase)
            || normalized.Contains("/refint/", StringComparison.OrdinalIgnoreCase);
    }

    private void _IndexSharedFrameworkAssemblies(string frameworkName)
    {
        var coreLibLocation = typeof(object).Assembly.Location;
        if (string.IsNullOrEmpty(coreLibLocation))
        {
            return;
        }

        // CoreLib lives under <dotnet-root>/shared/Microsoft.NETCore.App/<version>/System.Private.CoreLib.dll.
        var runtimeVersionDir = Path.GetDirectoryName(coreLibLocation);
        var netCoreAppDir = runtimeVersionDir is not null ? Path.GetDirectoryName(runtimeVersionDir) : null;
        var sharedDir = netCoreAppDir is not null ? Path.GetDirectoryName(netCoreAppDir) : null;
        if (string.IsNullOrEmpty(sharedDir))
        {
            return;
        }

        var frameworkDir = Path.Combine(sharedDir, frameworkName);
        if (!Directory.Exists(frameworkDir))
        {
            return;
        }

        var runtimeVersionName = Path.GetFileName(runtimeVersionDir);
        var candidateDir = !string.IsNullOrEmpty(runtimeVersionName)
            ? Path.Combine(frameworkDir, runtimeVersionName)
            : null;

        if (candidateDir is null || !Directory.Exists(candidateDir))
        {
            var majorPrefix = Environment.Version.Major.ToString(CultureInfo.InvariantCulture) + ".";
            candidateDir = Directory
                .EnumerateDirectories(frameworkDir)
                .Where(d => Path.GetFileName(d).StartsWith(majorPrefix, StringComparison.Ordinal))
                .OrderByDescending(static d => _ParseFrameworkVersion(Path.GetFileName(d)))
                .FirstOrDefault();
        }

        if (candidateDir is null || !Directory.Exists(candidateDir))
        {
            return;
        }

        foreach (var dll in Directory.EnumerateFiles(candidateDir, "*.dll"))
        {
            _IndexAssemblyPath(dll, skipRefAssemblies: true);
        }
    }

    private static Version _ParseFrameworkVersion(string directoryName)
    {
        var dashIndex = directoryName.IndexOf('-', StringComparison.Ordinal);
        var versionPart = dashIndex >= 0 ? directoryName[..dashIndex] : directoryName;
        return Version.TryParse(versionPart, out var parsed) ? parsed : new Version(0, 0);
    }

    private IReadOnlyDictionary<string, object?> _ExtractDefaults(string metadataTypeName, string assemblyName)
    {
        try
        {
            var type = _ResolveRuntimeType(metadataTypeName, assemblyName);
            if (type is null || type.IsAbstract || type.IsInterface || type.ContainsGenericParameters)
            {
                return _Empty;
            }

            if (!type.IsValueType && type.GetConstructor(Type.EmptyTypes) is null)
            {
                return _Empty;
            }

            var instance = Activator.CreateInstance(type);
            if (instance is null)
            {
                return _Empty;
            }

            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var defaults = new Dictionary<string, object?>(StringComparer.Ordinal);

            for (var current = type; current is not null && current != typeof(object); current = current.BaseType)
            {
                foreach (
                    var property in current.GetProperties(
                        BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly
                    )
                )
                {
                    if (property.GetIndexParameters().Length > 0 || !seenNames.Add(property.Name))
                    {
                        continue;
                    }

                    if (!property.CanRead)
                    {
                        continue;
                    }

                    try
                    {
                        defaults[property.Name] = property.GetValue(instance);
                    }
#pragma warning disable ERP022 // Best-effort default extraction skips properties whose getters throw on an unconfigured instance.
                    catch (Exception)
                    {
                        // Skip properties whose getters throw on a newly constructed options instance.
                    }
#pragma warning restore ERP022
                }
            }

            return defaults;
        }
#pragma warning disable ERP022 // Best-effort default extraction falls back to omitting defaults when runtime load/instantiation fails.
        catch (Exception)
        {
            return _Empty;
        }
#pragma warning restore ERP022
    }

    private Type? _ResolveRuntimeType(string metadataTypeName, string assemblyName)
    {
        if (!_inputLoadAttempted)
        {
            _inputLoadAttempted = true;
            try
            {
                _inputAssembly = _loadContext.LoadFromAssemblyPath(_inputAssemblyPath);
            }
#pragma warning disable ERP022 // Unloadable target assembly falls back to omitting default values.
            catch (Exception)
            {
                _inputAssembly = null;
            }
#pragma warning restore ERP022
        }

        if (
            _inputAssembly is not null
            && string.Equals(_inputAssembly.GetName().Name, assemblyName, StringComparison.OrdinalIgnoreCase)
        )
        {
            return _inputAssembly.GetType(metadataTypeName, throwOnError: false);
        }

        if (_runtimeAssemblyPaths.TryGetValue(assemblyName, out var assemblyPath))
        {
            var loaded = _loadContext.LoadFromAssemblyPath(assemblyPath);
            return loaded.GetType(metadataTypeName, throwOnError: false);
        }

        try
        {
            var defaultAssembly = AssemblyLoadContext.Default.LoadFromAssemblyName(new AssemblyName(assemblyName));
            return defaultAssembly.GetType(metadataTypeName, throwOnError: false);
        }
#pragma warning disable ERP022 // Missing assembly in default ALC returns null so caller omits defaults cleanly.
        catch (Exception)
        {
            return null;
        }
#pragma warning restore ERP022
    }

    private sealed class SchemaAssemblyLoadContext(Dictionary<string, string> runtimeAssemblyPaths)
        : AssemblyLoadContext("HeadlessConfigurationSchemaGenerator", isCollectible: true)
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            // Prefer already-loaded runtime/framework assemblies so metadata-only targeting pack
            // reference assemblies are never loaded into this execution context.
            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
#pragma warning disable ERP022 // Default ALC probe miss falls through to runtime copy-local reference lookup.
            catch (Exception)
            {
                // Fall back to runtime copy-local reference assemblies provided by MSBuild.
            }
#pragma warning restore ERP022

            if (
                assemblyName.Name is not null
                && runtimeAssemblyPaths.TryGetValue(assemblyName.Name, out var assemblyPath)
            )
            {
                return LoadFromAssemblyPath(assemblyPath);
            }

            return null;
        }
    }
}
