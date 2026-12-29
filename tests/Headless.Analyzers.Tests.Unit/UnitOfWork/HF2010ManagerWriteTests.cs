// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests.UnitOfWork;

/// <summary>
/// HF2010: a permission, setting, or feature manager write that commits alone, called while a unit of work is in scope.
/// </summary>
public sealed class HF2010ManagerWriteTests : TestBase
{
    private const string _Prelude = """
        using System.Collections.Generic;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Features;
        using Headless.Permissions;
        using Headless.Settings;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;

        public static class Keys
        {
            public static readonly Permission Edit = new("Orders.Edit");
            public static readonly Setting<int> Limit = new("Orders.Limit", SettingScope.User);
            public static readonly Feature<int> Seats = new("Orders.Seats");
            public static readonly Feature<bool> Export = new("Orders.Export");
            public static readonly Dictionary<string, string?> Texts = [];
            public static readonly Dictionary<string, bool?> Grants = [];
        }

        """;

    /// <summary>Every write in the table: the unit accessor, the write's name without its suffix, and its arguments.</summary>
    public static TheoryData<string, string, string> Writes =>
        new()
        {
            { "Permissions", "Set", """Keys.Edit, "Role", "admin", true""" },
            { "Permissions", "Set", """[Keys.Edit], "Role", "admin", true""" },
            { "Permissions", "SetVersioned", """Keys.Grants, "Role", "admin", "v1" """ },
            { "Permissions", "Unset", """Keys.Edit, "Role", "admin" """ },
            { "Permissions", "Unset", """[Keys.Edit], "Role", "admin" """ },
            { "Permissions", "Delete", """ "Role", "admin" """ },
            { "Permissions", "Delete", """ "Role", ["admin"]""" },
            { "Permissions", "DeleteByProviderKeyPrefix", """ "Role", "team:" """ },
            { "Permissions", "GrantToUser", """Keys.Edit, "u1" """ },
            { "Permissions", "GrantToUser", """[Keys.Edit], "u1" """ },
            { "Permissions", "RevokeFromUser", """Keys.Edit, "u1" """ },
            { "Permissions", "UnsetForUser", """Keys.Edit, "u1" """ },
            { "Permissions", "GrantToRole", """Keys.Edit, "admin" """ },
            { "Permissions", "RevokeFromRole", """Keys.Edit, "admin" """ },
            { "Permissions", "UnsetForRole", """Keys.Edit, "admin" """ },
            { "Settings", "Set", """Keys.Limit, 5, "Tenant", "t1" """ },
            { "Settings", "Set", """Keys.Texts, "Tenant", "t1" """ },
            { "Settings", "SetVersioned", """Keys.Texts, "Tenant", "t1", "v1" """ },
            { "Settings", "Unset", """Keys.Limit, "Tenant", "t1" """ },
            { "Settings", "Delete", """ "Tenant", "t1" """ },
            { "Settings", "Delete", """ "Workspace", ["ws:u1"]""" },
            { "Settings", "DeleteByProviderKeyPrefix", """ "Workspace", "ws:" """ },
            { "Settings", "SetGlobal", "Keys.Limit, 5" },
            { "Settings", "UnsetGlobal", "Keys.Limit" },
            { "Settings", "SetAllGlobal", "Keys.Texts" },
            { "Settings", "SetForTenant", """Keys.Limit, 5, "t1" """ },
            { "Settings", "UnsetForTenant", """Keys.Limit, "t1" """ },
            { "Settings", "SetAllForTenant", """Keys.Texts, "t1" """ },
            { "Settings", "SetForUser", """Keys.Limit, 5, "u1" """ },
            { "Settings", "UnsetForUser", """Keys.Limit, "u1" """ },
            { "Settings", "SetAllForUser", """Keys.Texts, "u1" """ },
            { "Features", "Set", """Keys.Seats, 5, "Tenant", "t1" """ },
            { "Features", "Set", """Keys.Texts, "Tenant", "t1" """ },
            { "Features", "SetVersioned", """Keys.Texts, "Tenant", "t1", "v1" """ },
            { "Features", "Unset", """Keys.Seats, "Tenant", "t1" """ },
            { "Features", "Delete", """ "Tenant", "t1" """ },
            { "Features", "Delete", """ "Workspace", ["ws:u1"]""" },
            { "Features", "DeleteByProviderKeyPrefix", """ "Workspace", "ws:" """ },
            { "Features", "SetForTenant", """Keys.Seats, 5, "t1" """ },
            { "Features", "UnsetForTenant", """Keys.Seats, "t1" """ },
            { "Features", "SetAllForTenant", """Keys.Texts, "t1" """ },
            { "Features", "GrantToTenant", """Keys.Export, "t1" """ },
            { "Features", "RevokeFromTenant", """[Keys.Export], "t1" """ },
            { "Features", "DeleteForTenant", """ "t1" """ },
            { "Features", "SetForEdition", """Keys.Seats, 5, "pro" """ },
            { "Features", "UnsetForEdition", """Keys.Seats, "pro" """ },
            { "Features", "SetAllForEdition", """Keys.Texts, "pro" """ },
            { "Features", "GrantToEdition", """Keys.Export, "pro" """ },
            { "Features", "RevokeFromEdition", """[Keys.Export], "pro" """ },
            { "Features", "DeleteForEdition", """ "pro" """ },
        };

    [Theory]
    [MemberData(nameof(Writes))]
    public async Task should_report_a_write_that_commits_alone_and_fix_it_onto_the_unit(
        string accessor,
        string write,
        string arguments
    )
    {
        var source = _Handler($"await {accessor.ToLowerInvariant()}.{write}AndCommitAsync({arguments.Trim()}, token);");

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2010");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain($"'unit.{accessor}.{write}Async'")
            .And.Contain("unit of work 'unit'");
        (await AnalyzerHarness.FixAsync(source, AbortToken))
            .Should()
            .Contain($"await unit.{accessor}.{write}Async({arguments.Trim()}, token);");
    }

    [Fact]
    public async Task should_fix_every_write_in_a_document_and_keep_explicit_type_arguments()
    {
        var fixedSource = await AnalyzerHarness.FixAllAsync(
            _Handler(
                """
                await settings.SetForTenantAndCommitAsync<int>(Keys.Limit, 5, "t1", token);
                await features.GrantToTenantAndCommitAsync(Keys.Export, "t1", token);
                """
            ),
            AbortToken
        );

        fixedSource.Should().Contain("""await unit.Settings.SetForTenantAsync<int>(Keys.Limit, 5, "t1", token);""");
        fixedSource.Should().Contain("""await unit.Features.GrantToTenantAsync(Keys.Export, "t1", token);""");
    }

    [Fact]
    public async Task should_report_an_extension_called_as_a_static_method_without_a_fix()
    {
        var source = _Handler(
            """await PermissionManagerExtensions.GrantToUserAndCommitAsync(permissions, Keys.Edit, "u1", token);"""
        );

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().ContainSingle().Which.Id.Should().Be("HF2010");
        (await AnalyzerHarness.GetFixesAsync(source, AbortToken)).Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_reads_or_writes_through_the_unit()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Handler(
                """
                _ = await settings.GetForTenantAsync(Keys.Limit, "t1", cancellationToken: token);
                _ = await features.IsEnabledAsync(Keys.Export, token);
                await unit.Permissions.GrantToUserAsync(Keys.Edit, "u1", token);
                await unit.Settings.SetForTenantAsync(Keys.Limit, 5, "t1", token);
                await unit.Features.GrantToTenantAsync(Keys.Export, "t1", token);
                """
            ),
            AbortToken
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_not_report_without_a_unit_in_scope()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeAsync(
            _Prelude
                + """
                public sealed class Handler(ISettingManager settings)
                {
                    public Task Handle(CancellationToken ct) => settings.SetGlobalAndCommitAsync(Keys.Limit, 5, ct);
                }
                """,
            AbortToken
        );

        diagnostics.Should().BeEmpty();
    }

    private static string _Handler(string statements) =>
        _Prelude
        + $$"""
            public sealed class Handler(
                IPermissionManager permissions,
                ISettingManager settings,
                IFeatureManager features,
                IUnitOfWorkFactory factory
            )
            {
                public Task Handle(DbContext db, CancellationToken ct) =>
                    factory.RunAsync(db, async (unit, token) =>
                    {
                        {{statements}}
                    }, cancellationToken: ct);
            }
            """;
}
