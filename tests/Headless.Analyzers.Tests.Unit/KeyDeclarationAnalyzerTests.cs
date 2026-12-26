// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Analyzers;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

public sealed class KeyDeclarationAnalyzerTests : TestBase
{
    [Theory]
    [InlineData("public static readonly Permission Edit = new(\"Orders.Edit\");")]
    [InlineData("private static readonly Permission _Edit = new Permission(\"Orders.Edit\");")]
    [InlineData("const string Name = \"Orders.Edit\"; public static readonly Permission Edit = new(Name);")]
    [InlineData("const string Group = \"Orders\"; public static readonly Permission Edit = new(Group + \".Edit\");")]
    [InlineData("public static readonly Permission Edit = new(nameof(Edit));")]
    [InlineData("public static readonly Setting<int> Limit = new(\"Orders.Limit\", SettingScope.Tenant);")]
    [InlineData("public static readonly Setting Limit = new Setting<int>(\"Orders.Limit\", SettingScope.Tenant);")]
    [InlineData("public static readonly Setting<int> Limit = new(scope: SettingScope.Tenant, name: \"Orders.Limit\");")]
    [InlineData("public static readonly Feature<bool> Export = new(\"Orders.Export\");")]
    [InlineData("static readonly Permission Edit; static Keys() { Edit = new(\"Orders.Edit\"); }")]
    [InlineData("static Permission Make(string name) => Permission.FromRuntimeName(name);")]
    [InlineData("static Setting<int> Make(string name) => Setting.FromRuntimeName<int>(name);")]
    [InlineData("static Feature<bool> Make(string name) => Feature.FromRuntimeName<bool>(name);")]
    [InlineData("static object Make(string name) => new List<Permission>();")]
    public async Task should_accept_a_declared_key_and_a_run_time_name(string member)
    {
        (await _AnalyzeAsync(member)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("static Permission Make() => new(\"Orders.Edit\");", "Permission")]
    [InlineData("static Permission Edit { get; } = new(\"Orders.Edit\");", "Permission")]
    [InlineData("static Permission Edit => new(\"Orders.Edit\");", "Permission")]
    [InlineData("static Permission Edit = new(\"Orders.Edit\");", "Permission")]
    [InlineData("readonly Permission Edit = new(\"Orders.Edit\");", "Permission")]
    [InlineData("static readonly Permission[] All = [new(\"Orders.Edit\")];", "Permission")]
    [InlineData(
        "static void M(Setting<int> x) { } static void N() => M(new(\"A\", SettingScope.User));",
        "Setting<int>"
    )]
    [InlineData("static object Make() => new Feature<bool>(\"Orders.Export\");", "Feature<bool>")]
    public async Task should_report_a_key_made_outside_a_static_readonly_field(string member, string type)
    {
        _ShouldReport(await _AnalyzeAsync(member), type, "outside a 'static readonly' field");
    }

    [Theory]
    [InlineData("static string Name() => \"A\"; static readonly Permission Edit = new(Name());", "Permission")]
    [InlineData("static readonly string Name = \"A\"; static readonly Permission Edit = new(Name);", "Permission")]
    [InlineData("static readonly Feature<bool> Export = new($\"Orders.{Environment.MachineName}\");", "Feature<bool>")]
    [InlineData(
        "static readonly Setting<int> Limit = new(scope: SettingScope.User, name: Environment.MachineName);",
        "Setting<int>"
    )]
    public async Task should_report_a_field_whose_name_is_not_a_constant(string member, string type)
    {
        _ShouldReport(await _AnalyzeAsync(member), type, "with a name that is not a constant");
    }

    private static void _ShouldReport(ImmutableArray<Diagnostic> diagnostics, string type, string problem)
    {
        var diagnostic = diagnostics.Should().ContainSingle().Subject;

        diagnostic.Id.Should().Be("HF3006");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"This '{type}' is created {problem}")
            .And.Contain($"call '{type.Split('<')[0]}.FromRuntimeName'");
    }

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string members)
    {
        return AnalyzerHarness.AnalyzeAsync(
            $"public class Keys {{ {members} }}",
            AbortToken,
            new KeyDeclarationAnalyzer()
        );
    }
}
