// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using System.Security.Claims;
using Headless.Caching;
using Headless.Context;
using Headless.MultiTenancy;
using Headless.Primitives;

namespace Headless.Management.Benchmarks;

/// <summary>
/// Stands in for a dependency a warm read never touches: every call throws, so a benchmark that stops being warm fails
/// instead of measuring something else.
/// </summary>
public class Untouched : DispatchProxy
{
    public static T Create<T>()
        where T : class => Create<T, Untouched>();

    protected override object Invoke(MethodInfo? targetMethod, object?[]? args) =>
        throw new InvalidOperationException(
            $"A warm read called {targetMethod?.DeclaringType?.Name}.{targetMethod?.Name}."
        );
}

internal static class BenchmarkCache
{
    public static InMemoryCache Create() => new(TimeProvider.System, new InMemoryCacheOptions());
}

internal sealed class BenchmarkUser : ICurrentUser
{
    public static readonly UserId Id = new("user-1");

    public ClaimsPrincipal? Principal => null;

    public bool IsAuthenticated => true;

    public UserId? UserId => Id;

    public string? AccountType => null;

    public AccountId? AccountId => null;

    public IReadOnlySet<string> Roles { get; } = new HashSet<string>(StringComparer.Ordinal) { "admin", "editor" };
}

internal sealed class BenchmarkTenant : ICurrentTenant
{
    public const string TenantId = "tenant-1";

    public bool IsAvailable => true;

    public string? Id => TenantId;

    public string? Name => null;

    public IDisposable Change(string? id, string? name = null) => throw new NotSupportedException();
}
