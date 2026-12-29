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
    [InlineData("static readonly Setting<int> Limit; static Keys() { Limit = new(\"Limit\", SettingScope.User); }")]
    [InlineData("static readonly Feature<bool> Export; static Keys() { Export = new(\"Orders.Export\"); }")]
    [InlineData("static readonly CacheEntry<int> Latest; static Keys() { Latest = new(\"latest\"); }")]
    [InlineData("static readonly LockKey Seed; static Keys() { Seed = new(\"seed\"); }")]
    [InlineData("static readonly CacheEntry<int, string> Orders = new(\"orders\");")]
    [InlineData("static readonly CacheEntry<int> Latest = new(\"latest\");")]
    [InlineData("static readonly LockKey<Guid> Wallet = new(\"wallet\");")]
    [InlineData("static readonly LockKey Seed = new(\"seed\");")]
    [InlineData("static Permission Make(string name) => Permission.FromRuntimeName(name);")]
    [InlineData("static Setting<int> Make(string name) => Setting.FromRuntimeName<int>(name);")]
    [InlineData("static Feature<bool> Make(string name) => Feature.FromRuntimeName<bool>(name);")]
    [InlineData("static object Make(string name) => new List<Permission>();")]
    [InlineData("public static readonly CommittedTopic<Version> Released = new(\"app_v2.version-released\");")]
    [InlineData("static readonly SignalTopic<Version> Released = new(name: \"released\");")]
    [InlineData("static SignalTopic<Version> Make(string name) => SignalTopic.FromRuntimeName<Version>(name);")]
    public async Task should_accept_a_declared_key_and_a_run_time_name(string member)
    {
        (await _AnalyzeAsync(member)).Should().BeEmpty();
    }

    [Theory]
    [InlineData("new CacheEntry<int>(\"geo:countries\")", "CacheEntry<int>", "'geo.countries'")]
    [InlineData("new LockKey(\"legacy:seed\")", "LockKey", "'legacy.seed'")]
    [InlineData("new CacheEntry<Type, int>(\"types\")", "CacheEntry<Type, int>", "'Type' has no text form")]
    [InlineData("new LockKey<(int, int)>(\"period\")", "LockKey<(int, int)>", "has no text form")]
    [InlineData("new CacheEntry<int>(null!)", "CacheEntry<int>", "its name is null; pass a constant name")]
    [InlineData("new CacheEntry<int>(\"\")", "CacheEntry<int>", "its name is blank; pass a constant name with text")]
    [InlineData("new CacheEntry<int, int>(\" \")", "CacheEntry<int, int>", "its name is blank")]
    [InlineData("new CacheEntry<int, int>(default!)", "CacheEntry<int, int>", "its name is null")]
    [InlineData("new LockKey(\"\\t\")", "LockKey", "its name is blank")]
    [InlineData("new LockKey(default(string)!)", "LockKey", "its name is null")]
    [InlineData("new LockKey<int>((string)null!)", "LockKey<int>", "its name is null")]
    [InlineData("new LockKey<int>(\"\")", "LockKey<int>", "its name is blank")]
    [InlineData("new LockKey<Type>(formatKey: type => type.Name, name: \"\")", "LockKey<Type>", "its name is blank")]
    [InlineData("new CacheEntry<Type, int>(\"\")", "CacheEntry<Type, int>", "its name is blank")]
    [InlineData("new Permission(\"\")", "Permission", "its name is blank")]
    [InlineData("new Permission(null!)", "Permission", "its name is null")]
    [InlineData("new Setting<int>(scope: SettingScope.User, name: \" \")", "Setting<int>", "its name is blank")]
    [InlineData("new Setting<int>(\"Limit\", default)", "Setting<int>", "its scope is not a member of 'SettingScope'")]
    [InlineData("new Setting<int>(scope: (SettingScope)9, name: \"Limit\")", "Setting<int>", "its scope is not")]
    [InlineData("new Feature<bool>(\"\")", "Feature<bool>", "its name is blank")]
    [InlineData("new SignalTopic<Version>(\"\")", "SignalTopic<Version>", "its name is blank")]
    [InlineData("new SignalTopic<Version>(\"app:released\")", "SignalTopic<Version>", "contains ':'")]
    [InlineData("new CommittedTopic<Version>(\"app released\")", "CommittedTopic<Version>", "contains ' '")]
    [InlineData("new CommittedTopic<Version>(\"app..released\")", "CommittedTopic<Version>", "has an empty part")]
    [InlineData("new CommittedTopic<Version>(\".released\")", "CommittedTopic<Version>", "has an empty part")]
    [InlineData("new CommittedTopic<Version>(\"released.\")", "CommittedTopic<Version>", "has an empty part")]
    [InlineData(
        "new CacheEntry<int, int>(\"orders\", null!)",
        "CacheEntry<int, int>",
        "remove the argument, because 'int'"
    )]
    [InlineData("new LockKey<int>(\"orders\", default!)", "LockKey<int>", "remove the argument, because 'int'")]
    [InlineData("new LockKey<int>(\"orders\", (Func<int, string>)null!)", "LockKey<int>", "remove the argument")]
    [InlineData("new LockKey<int>(\"orders\", default(Func<int, string>)!)", "LockKey<int>", "remove the argument")]
    [InlineData("new CacheEntry<Type, int>(\"types\", null!)", "CacheEntry<Type, int>", "'Type' has no text form")]
    [InlineData("new LockKey<Type>(formatKey: null!, name: \"types\")", "LockKey<Type>", "'Type' has no text form")]
    public async Task should_report_only_the_refusal_of_a_declaration_whose_constructor_always_throws(
        string creation,
        string type,
        string reason
    )
    {
        // A field and a method alike: moving the declaration would not make the constructor accept it.
        foreach (
            var member in (string[])
                [$"static readonly object Key = {creation};", $"static object Make() => {creation};"]
        )
        {
            var diagnostic = (await _AnalyzeAsync(member)).Should().ContainSingle().Subject;

            diagnostic.Id.Should().Be("HF3005");
            diagnostic
                .GetMessage(CultureInfo.InvariantCulture)
                .Should()
                .StartWith($"'{type}' cannot be created")
                .And.Contain(reason);
        }
    }

    [Theory]
    [InlineData(200, false)]
    [InlineData(201, true)]
    public async Task should_report_a_topic_name_longer_than_a_broker_address_allows(int length, bool isReported)
    {
        var name = new string('a', length);

        var diagnostics = await _AnalyzeAsync($"static readonly SignalTopic<Version> Released = new(\"{name}\");");

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal(isReported ? ["HF3005"] : []);
    }

    [Theory]
    [InlineData("CacheEntry<int, int>", "\"geo:districts\"")]
    [InlineData("CacheEntry<string, int>", "\"orders\"")]
    [InlineData("CacheEntry<Guid, int>", "\"orders\"")]
    [InlineData("CacheEntry<DayOfWeek, int>", "\"orders\"")]
    [InlineData("CacheEntry<UserId, int>", "\"users\"")]
    [InlineData("CacheEntry<Month, int>", "\"months\"")]
    [InlineData("CacheEntry<Type, int>", "\"types\", type => type.FullName!")]
    [InlineData("LockKey<(int A, int B)>", "\"period\", key => $\"{key.A}-{key.B}\"")]
    [InlineData("LockKey<int>", "formatKey: key => $\"{key}\", name: \"orders\"")]
    public async Task should_accept_a_key_type_with_a_text_form_or_a_function(string type, string arguments)
    {
        (await _AnalyzeAsync($"static readonly {type} Key = new({arguments});")).Should().BeEmpty();
    }

    [Fact]
    public async Task should_accept_a_declaration_over_a_type_parameter()
    {
        const string source = """
            public static class Keys<TKey> where TKey : notnull
            {
                public static readonly CacheEntry<TKey, int> Entry = new("entries");
            }
            """;

        (await AnalyzerHarness.AnalyzeAsync(source, AbortToken, new KeyDeclarationAnalyzer())).Should().BeEmpty();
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
