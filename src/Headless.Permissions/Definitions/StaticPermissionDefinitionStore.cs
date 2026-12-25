// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Headless.Permissions;

/// <summary>
/// Default implementation of <see cref="IStaticPermissionDefinitionStore"/>. Definitions are built and validated once
/// on first access (and eagerly at host startup via the permissions startup validator) via a thread-safe
/// <see cref="Lazy{T}"/> from all registered <see cref="IPermissionDefinitionProvider"/> implementations. The
/// resulting flat permission dictionary is keyed by name using ordinal comparison.
/// </summary>
/// <exception cref="InvalidOperationException">
/// Thrown when two providers define a permission with the same name, when a permission's
/// <see cref="PermissionDefinition.DependsOn"/> references an unknown permission name, or when the
/// <see cref="PermissionDefinition.DependsOn"/> graph contains a cycle.
/// </exception>
internal sealed class StaticPermissionDefinitionStore : IStaticPermissionDefinitionStore
{
    private readonly Lazy<StaticPermissionCatalog> _lazyCatalog;
    private readonly PermissionManagementProvidersOptions _options;
    private readonly IServiceScopeFactory _serviceScopeFactory;

    public StaticPermissionDefinitionStore(
        IServiceScopeFactory serviceScopeFactory,
        IOptions<PermissionManagementProvidersOptions> optionsAccessor
    )
    {
        _serviceScopeFactory = serviceScopeFactory;
        _options = optionsAccessor.Value;

        _lazyCatalog = new Lazy<StaticPermissionCatalog>(_BuildCatalog, isThreadSafe: true);
    }

    public Task<PermissionDefinition?> GetOrDefaultPermissionAsync(
        string name,
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult(_lazyCatalog.Value.Permissions.GetOrDefault(name));
    }

    public Task<IReadOnlyCollection<PermissionDefinition>> GetAllPermissionsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IReadOnlyCollection<PermissionDefinition>>(_lazyCatalog.Value.Permissions.Values);
    }

    public Task<IReadOnlyCollection<PermissionGroupDefinition>> GetGroupsAsync(
        CancellationToken cancellationToken = default
    )
    {
        cancellationToken.ThrowIfCancellationRequested();

        return Task.FromResult<IReadOnlyCollection<PermissionGroupDefinition>>(_lazyCatalog.Value.Groups.Values);
    }

    #region Helpers

    private StaticPermissionCatalog _BuildCatalog()
    {
        var groups = _CreatePermissionGroupDefinitions();
        var permissions = _CreatePermissionDefinitions(groups);
        _ValidateDependencyGraph(permissions);

        return new StaticPermissionCatalog(groups, permissions);
    }

    private static Dictionary<string, PermissionDefinition> _CreatePermissionDefinitions(
        Dictionary<string, PermissionGroupDefinition> groups
    )
    {
        var permissions = new Dictionary<string, PermissionDefinition>(StringComparer.Ordinal);

        foreach (var groupDefinition in groups.Values)
        {
            foreach (var permission in groupDefinition.Permissions)
            {
                addPermissionToDictionaryRecursively(permissions, permission);
            }
        }

        return permissions;

        static void addPermissionToDictionaryRecursively(
            Dictionary<string, PermissionDefinition> permissions,
            PermissionDefinition permission
        )
        {
            if (!permissions.TryAdd(permission.Name, permission))
            {
                throw new InvalidOperationException("Duplicate permission name: " + permission.Name);
            }

            foreach (var child in permission.Children)
            {
                addPermissionToDictionaryRecursively(permissions, child);
            }
        }
    }

    private static void _ValidateDependencyGraph(Dictionary<string, PermissionDefinition> permissions)
    {
        foreach (var permission in permissions.Values)
        {
            foreach (var dependency in permission.DependsOn)
            {
                if (!permissions.ContainsKey(dependency))
                {
                    throw new InvalidOperationException(
                        $"Permission '{permission.Name}' depends on unknown permission '{dependency}'."
                    );
                }
            }
        }

        // Three-color iterative DFS (0 = unvisited, 1 = visiting, 2 = visited) catches self-cycles and
        // multi-hop cycles without risking stack overflow on deep chains, while permitting valid DAGs and diamonds.
        var states = new Dictionary<string, byte>(permissions.Count, StringComparer.Ordinal);
        var stack = new List<(PermissionDefinition Node, int NextDependencyIndex)>();

        foreach (var permission in permissions.Values)
        {
            if (states.GetValueOrDefault(permission.Name) != 0)
            {
                continue;
            }

            states[permission.Name] = 1;
            stack.Add((permission, 0));

            while (stack.Count > 0)
            {
                var topIndex = stack.Count - 1;
                var (node, dependencyIndex) = stack[topIndex];

                if (dependencyIndex >= node.DependsOn.Count)
                {
                    states[node.Name] = 2;
                    stack.RemoveAt(topIndex);

                    continue;
                }

                stack[topIndex] = (node, dependencyIndex + 1);
                var dependency = node.DependsOn[dependencyIndex];
                var dependencyState = states.GetValueOrDefault(dependency);

                if (dependencyState == 1)
                {
                    var cycleStart = stack.FindIndex(frame =>
                        string.Equals(frame.Node.Name, dependency, StringComparison.Ordinal)
                    );
                    var cycle = string.Join(
                        " -> ",
                        stack.Skip(cycleStart).Select(static frame => frame.Node.Name).Append(dependency)
                    );

                    throw new InvalidOperationException($"Circular permission dependency detected: {cycle}.");
                }

                if (dependencyState == 0)
                {
                    states[dependency] = 1;
                    stack.Add((permissions[dependency], 0));
                }
            }
        }
    }

    private Dictionary<string, PermissionGroupDefinition> _CreatePermissionGroupDefinitions()
    {
        var context = new PermissionDefinitionContext();
        using var scope = _serviceScopeFactory.CreateScope();

        foreach (var providerType in _options.DefinitionProviders)
        {
            var provider = (IPermissionDefinitionProvider)scope.ServiceProvider.GetRequiredService(providerType);
            provider.Define(context);
        }

        return context.Groups;
    }

    private sealed record StaticPermissionCatalog(
        Dictionary<string, PermissionGroupDefinition> Groups,
        Dictionary<string, PermissionDefinition> Permissions
    );

    #endregion
}

/// <summary>
/// Read-only access to permission definitions declared in code via registered
/// <see cref="IPermissionDefinitionProvider"/> implementations.
/// </summary>
public interface IStaticPermissionDefinitionStore
{
    /// <summary>
    /// Finds a permission by name in the code-defined static store.
    /// Returns <see langword="null"/> if no such permission exists.
    /// </summary>
    Task<PermissionDefinition?> GetOrDefaultPermissionAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>Returns all statically-defined permissions, flattened across every group and nested child.</summary>
    Task<IReadOnlyCollection<PermissionDefinition>> GetAllPermissionsAsync(
        CancellationToken cancellationToken = default
    );

    /// <summary>Returns all statically-defined permission groups.</summary>
    Task<IReadOnlyCollection<PermissionGroupDefinition>> GetGroupsAsync(CancellationToken cancellationToken = default);
}
