// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Reflection;
using Headless.DistributedLocks;
using Headless.Emails;
using Headless.Features;
using Headless.Fencing;
using Headless.Idempotency;
using Headless.Jobs;
using Headless.Messaging;
using Headless.Permissions;
using Headless.PushNotifications;
using Headless.PushNotifications.Apns;
using Headless.PushNotifications.Firebase;
using Headless.Settings;
using Headless.Sms;
using Headless.Testing.Tests;
using Headless.UnitOfWork.Analyzers;

namespace Tests;

/// <summary>
/// Checks the analyzer's table against the real receivers. The analyzer matches members by name, so a renamed or added
/// member would otherwise leave its rule silent with no compile error.
/// </summary>
public sealed class ReceiverRuleTests : TestBase
{
    private const string _CommitSuffix = "AndCommitAsync";

    /// <summary>The job reads, which commit nothing and need no rule.</summary>
    private static readonly string[] _JobReads =
    [
        nameof(IJobScheduler.GetWorkflowAsync),
        nameof(IJobScheduler.GetWorkflowEventsAsync),
    ];

    /// <summary>How the reads of the permission, setting, and feature managers begin.</summary>
    private static readonly string[] _ManagerReadPrefixes = ["Get", "Is", "Ensure"];

    private static readonly Assembly[] _Assemblies =
    [
        typeof(IBus).Assembly,
        typeof(IQueue).Assembly,
        typeof(UnitOfWorkOutbox).Assembly,
        typeof(IJobScheduler).Assembly,
        typeof(IDistributedLock).Assembly,
        typeof(DistributedLockExtensions).Assembly,
        typeof(IFencedLeases).Assembly,
        typeof(IIdempotentOperations).Assembly,
        typeof(HttpIdempotencyScrubExtensions).Assembly,
        typeof(IPermissionManager).Assembly,
        typeof(ISettingManager).Assembly,
        typeof(IFeatureManager).Assembly,
        typeof(IEmailSender).Assembly,
        typeof(ISmsSender).Assembly,
        typeof(IPushNotificationService).Assembly,
        typeof(IApnsPushNotificationService).Assembly,
        typeof(IFcmPushNotificationService).Assembly,
        typeof(HttpClient).Assembly,
        typeof(System.Net.Http.Json.HttpClientJsonExtensions).Assembly,
    ];

    public static TheoryData<string> Receivers =>
        [.. ReceiverRule.All.Select(rule => rule.ReceiverMetadataName).Distinct(StringComparer.Ordinal)];

    public static TheoryData<Type> Managers =>
        [typeof(IPermissionManager), typeof(ISettingManager), typeof(IFeatureManager)];

    public static TheoryData<Type> JobReceivers =>
        [typeof(IJobScheduler), typeof(ITimeJobManager<>), typeof(ICronJobManager<>)];

    [Theory]
    [MemberData(nameof(Receivers))]
    public void should_name_only_members_the_receiver_has(string receiverMetadataName)
    {
        var members = _Members(_Type(receiverMetadataName)).Select(member => member.Name);

        _Watched(receiverMetadataName).Should().BeSubsetOf(members);
    }

    [Theory]
    [MemberData(nameof(Managers))]
    public void should_name_and_watch_every_manager_write_as_one_that_commits_alone(Type manager)
    {
        // Everything that is not a read is a write, so a new write without the suffix fails here.
        var writes = _Members(manager)
            .Select(member => member.Name)
            .Where(name => !_ManagerReadPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        writes.Should().OnlyContain(name => name.EndsWith(_CommitSuffix, StringComparison.Ordinal));
        _Watched(manager.FullName!).Should().BeEquivalentTo(writes);
    }

    [Theory]
    [MemberData(nameof(JobReceivers))]
    public void should_watch_every_job_member_that_writes(Type receiver)
    {
        var writes = _Members(receiver)
            .Select(member => member.Name)
            .Distinct(StringComparer.Ordinal)
            .Except(_JobReads);

        _Watched(receiver.FullName!).Should().BeEquivalentTo(writes);
    }

    [Theory]
    [MemberData(nameof(Managers))]
    [MemberData(nameof(JobReceivers))]
    public void should_give_the_unit_facade_exactly_the_enlisted_form_of_each_write(Type receiver)
    {
        var rule = ReceiverRule.All.Single(rule =>
            string.Equals(rule.ReceiverMetadataName, receiver.FullName, StringComparison.Ordinal)
            && rule.EnlistedMetadataName is not null
        );

        var expected = _Members(receiver)
            .Where(member => rule.Members.Contains(member.Name))
            .Select(member => _Signature(member, receiver, ReceiverRule.EnlistedMember(member.Name)));

        // The same overloads, parameter names included so a call with a named argument moves as it is, and nothing else:
        // a member the table does not name would be a write no rule knows, and on the jobs facades an operation that
        // commits on its own.
        var facade = _Type(rule.EnlistedMetadataName!);
        _Members(facade).Select(member => _Signature(member, facade, member.Name)).Should().BeEquivalentTo(expected);
    }

    [Fact]
    public void should_name_only_send_members_the_sender_has()
    {
        foreach (var (sender, members) in SendInsideBlockAnalyzer.Senders)
        {
            members.Should().BeSubsetOf(_Members(_Type(sender)).Select(member => member.Name), sender);
        }
    }

    [Fact]
    public void should_watch_every_member_of_the_framework_senders()
    {
        var framework = SendInsideBlockAnalyzer.Senders.Where(entry =>
            entry.Type.StartsWith("Headless.", StringComparison.Ordinal)
        );

        foreach (var (sender, members) in framework)
        {
            members.Should().BeEquivalentTo(_Members(_Type(sender)).Select(member => member.Name).Distinct(), sender);
        }
    }

    [Fact]
    public void should_watch_after_a_block_exactly_the_members_that_create_a_message_or_a_job()
    {
        foreach (var rule in EnqueueAfterBlockAnalyzer.Enqueues)
        {
            var enlisted = ReceiverRule
                .All.Single(candidate =>
                    string.Equals(candidate.ReceiverMetadataName, rule.ReceiverMetadataName, StringComparison.Ordinal)
                    && candidate.Accessor is not null
                )
                .Members.Except(["CancelKeyedAsync", "SignalAsync"]);

            rule.Members.Should().BeEquivalentTo(enlisted, rule.ReceiverMetadataName);
        }
    }

    [Theory]
    [InlineData("SetAndCommitAsync", "SetAsync")]
    [InlineData("GrantToUserAndCommitAsync", "GrantToUserAsync")]
    [InlineData("EnqueueAsync", "EnqueueAsync")]
    public void should_drop_only_the_commit_suffix_from_the_enlisted_name(string member, string enlisted) =>
        ReceiverRule.EnlistedMember(member).Should().Be(enlisted);

    private static IEnumerable<string> _Watched(string receiverMetadataName) =>
        ReceiverRule
            .All.Where(rule => string.Equals(rule.ReceiverMetadataName, receiverMetadataName, StringComparison.Ordinal))
            .SelectMany(rule => rule.Members);

    private static Type _Type(string metadataName) =>
        _Assemblies.Select(assembly => assembly.GetType(metadataName)).OfType<Type>().First();

    /// <summary>The type's own methods and every extension of it; an extension member compiles to a static method.</summary>
    private static IEnumerable<MethodInfo> _Members(Type type)
    {
        var extensions = _Assemblies
            .Distinct()
            .SelectMany(assembly => assembly.GetExportedTypes())
            // The compiler nests an extension block's marker methods; the callable form is on the holder itself.
            .Where(holder => holder is { IsAbstract: true, IsSealed: true, IsNested: false })
            .SelectMany(holder =>
                holder.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            )
            .Where(method => method.GetParameters() is [{ ParameterType: var first }, ..] && _IsSame(first, type));

        return type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Concat(extensions);
    }

    private static bool _IsSame(Type candidate, Type type) =>
        candidate == type || (candidate.IsGenericType && candidate.GetGenericTypeDefinition() == type);

    private static string _Signature(MethodInfo method, Type receiver, string name)
    {
        var parameters = method.GetParameters().Select(parameter => $"{parameter.ParameterType} {parameter.Name}");

        if (method.IsStatic && method.DeclaringType != receiver)
        {
            parameters = parameters.Skip(1);
        }

        return $"{method.ReturnType} {name}`{method.GetGenericArguments().Length}({string.Join(", ", parameters)})";
    }
}
