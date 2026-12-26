// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.Testing.Tests;
using Headless.UnitOfWork;

namespace Tests;

/// <summary>
/// An application runs a unit of work only through <c>RunAsync</c>. These tests read the public surface of every
/// package that declares a unit-of-work entry point, so a begin that becomes public again fails here.
/// </summary>
public sealed class UnitOfWorkPublicSurfaceTests : TestBase
{
    // One type per package that declares entry points. A new provider package adds its type here.
    private static readonly Assembly[] _EntryPointAssemblies =
    [
        typeof(IUnitOfWorkFactory).Assembly,
        typeof(UnitOfWorkRetryOptions).Assembly,
        typeof(UnitOfWorkFactoryEntityFrameworkExtensions).Assembly,
        typeof(UnitOfWorkFactoryPostgreSqlExtensions).Assembly,
        typeof(UnitOfWorkFactorySqlServerExtensions).Assembly,
        typeof(UnitOfWorkFactorySqliteExtensions).Assembly,
        typeof(HeadlessUnitOfWorkFactoryConflictExtensions).Assembly,
    ];

    private static IEnumerable<MethodInfo> _PublicMethods()
    {
        return _EntryPointAssemblies
            .SelectMany(assembly => assembly.GetExportedTypes())
            .SelectMany(type =>
                type.GetMethods(
                    BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly
                )
            );
    }

    private static bool _ReturnsAUnitLater(MethodInfo method)
    {
        var returned = method.ReturnType;

        return returned == typeof(Task<IUnitOfWork>) || returned == typeof(ValueTask<IUnitOfWork>);
    }

    [Fact]
    public void should_expose_no_public_begin_in_any_entry_point_package()
    {
        var begins = _PublicMethods()
            .Where(method =>
                method.Name.StartsWith("BeginAsync", StringComparison.Ordinal) || _ReturnsAUnitLater(method)
            )
            .Select(method => $"{method.DeclaringType!.FullName}.{method.Name}");

        begins.Should().BeEmpty("RunAsync is the only way an application opens a unit of work");
    }

    [Fact]
    public void should_still_expose_the_run_and_enlist_entry_points()
    {
        // Guards the scan above against reading nothing: the same query must find the surface that stays public.
        var declared = _PublicMethods()
            .Where(method =>
                method.Name.StartsWith("Run", StringComparison.Ordinal)
                || string.Equals(method.Name, "Enlist", StringComparison.Ordinal)
            )
            .Select(method => method.DeclaringType!.Assembly)
            .Distinct();

        declared.Should().Contain(_EntryPointAssemblies.Except([typeof(UnitOfWorkRetryOptions).Assembly]));
    }
}
