// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Testing.Tests;

namespace Tests;

public sealed class IgnoredResultAnalyzerTests : TestBase
{
    private const string _Fire = "static void Fire(Task task) { } ";
    private const string _Pending = "private Task<Result>? _pending; ";

    [Theory]
    [InlineData("void M() { Cancel(); }", "Cancel")]
    [InlineData("void M() => Cancel();", "Cancel")]
    [InlineData("void M() { CancelAsync(); }", "CancelAsync")]
    [InlineData("async Task M() { await CancelAsync(); }", "CancelAsync")]
    [InlineData("async Task M() => await CancelAsync();", "CancelAsync")]
    [InlineData("async Task M() { await FindAsync(); }", "FindAsync")]
    [InlineData("async Task M() { await LoadAsync(); }", "LoadAsync")]
    [InlineData("async Task M() { await FindAsync().ConfigureAwait(false); }", "FindAsync")]
    [InlineData("async Task M() { await LoadAsync().ConfigureAwait(false); }", "LoadAsync")]
    [InlineData("void M() { CancelAsync().ConfigureAwait(false); }", "CancelAsync")]
    [InlineData("void M() { LoadAsync().ConfigureAwait(false); }", "LoadAsync")]
    [InlineData("async Task M() { await LoadAsync().AsTask().WaitAsync(TimeSpan.Zero); }", "LoadAsync")]
    [InlineData("void M() { CancelAsync().GetAwaiter().GetResult(); }", "CancelAsync")]
    [InlineData("static void M(Sample? other) { other?.Cancel(); }", "Cancel")]
    [InlineData("async Task M(Task<Result> pending) { await pending; }", "pending")]
    [InlineData("void M() { Run(() => Cancel()); }", "Cancel")]
    [InlineData("Task M() => RunAsync(async () => await CancelAsync());", "CancelAsync")]
    [InlineData("Task M() => RunAsync(async () => { await FindAsync(); });", "FindAsync")]
    [InlineData("async Task M(bool cancel) { await (cancel ? CancelAsync() : Task.CompletedTask); }", "CancelAsync")]
    [InlineData(
        "async Task M(bool cancel) { await (cancel ? CancelAsync() : Task.CompletedTask).ConfigureAwait(false); }",
        "CancelAsync"
    )]
    [InlineData(
        "async Task M(bool cancel) { await (cancel ? CancelAsync() : Task.CompletedTask).WaitAsync(TimeSpan.Zero); }",
        "CancelAsync"
    )]
    [InlineData("async Task M(bool flag) { var a = CancelAsync(); await (flag ? a : Task.CompletedTask); }", "a")]
    [InlineData(
        "async Task M(Task<Result>? pending) { await (pending ?? CancelAsync()); _ = pending; }",
        "CancelAsync"
    )]
    [InlineData("async Task M() { Task<Result> a; await (a = CancelAsync()); }", "a")]
    [InlineData("static T Same<T>(T value) => value; async Task M() { await Same(CancelAsync()); }", "Same")]
    [InlineData(
        "static T Same<T>(T? value) where T : struct => value!.Value; void M() { Same<Result>(Cancel()); }",
        "Same"
    )]
    public async Task should_report_a_statement_that_drops_a_result(string member, string source)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(member, AbortToken);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3001");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"'{source}' returns 'Result")
            .And.Contain("this statement drops it");
    }

    [Theory]
    [InlineData("Task M() => RunAsync(() => CancelAsync());")]
    [InlineData("Task M() => RunAsync(() => { return CancelAsync(); });")]
    [InlineData("Task M() => RunAsync(CancelAsync);")]
    [InlineData("Task M() => CancelAsync();")]
    [InlineData("Task M() { return CancelAsync(); }")]
    [InlineData("Task M() { Task Local() => CancelAsync(); return Local(); }")]
    [InlineData("Task M(bool cancel) => cancel ? CancelAsync() : SaveAsync();")]
    [InlineData("Task M(int kind) => kind switch { 0 => CancelAsync(), _ => Task.CompletedTask };")]
    [InlineData("static Task M(Sample? other) => RunAsync(() => other?.CancelAsync() ?? Task.CompletedTask);")]
    [InlineData("static Task M(Sample? other) => other?.CancelAsync() ?? Task.CompletedTask;")]
    [InlineData("static void Fire(Task task) { } void M() { Fire(CancelAsync()); }")]
    [InlineData("ValueTask M() => new ValueTask(CancelAsync());")]
    [InlineData("Task M(bool cancel) => (cancel ? CancelAsync() : Task.CompletedTask).WaitAsync(TimeSpan.Zero);")]
    [InlineData(_Fire + "void M(bool cancel) { Fire(cancel ? CancelAsync() : Task.CompletedTask); }")]
    [InlineData(_Fire + "static void M(Sample? other) { Fire(other?.CancelAsync() ?? Task.CompletedTask); }")]
    [InlineData(_Fire + "void M(int kind) { Fire(kind switch { 0 => CancelAsync(), _ => Task.CompletedTask }); }")]
    [InlineData("ValueTask M(bool cancel) => new ValueTask(cancel ? CancelAsync() : Task.CompletedTask);")]
    public async Task should_report_a_result_task_passed_on_as_a_plain_task(string member)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(member, AbortToken);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3001");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith("'CancelAsync' returns 'Result', and passing it on as a plain Task drops it");
    }

    [Theory]
    [InlineData("void M() { _ = Cancel(); }")]
    [InlineData("void M() { _ = CancelAsync(); }")]
    [InlineData("async Task M() { _ = await CancelAsync(); }")]
    [InlineData("async Task M() { _ = await FindAsync().ConfigureAwait(false); }")]
    [InlineData("async Task M() => _ = await CancelAsync();")]
    [InlineData("Task M() => RunAsync(async () => { _ = await CancelAsync(); });")]
    [InlineData("async Task M() { Result result; result = await CancelAsync(); if (result.IsSuccess) { } }")]
    [InlineData("async Task M() { (await CancelAsync()).ThrowIfFailed(); }")]
    [InlineData("async Task M() { (await FindAsync()).GetValueOrThrow(); }")]
    [InlineData("Task<Result> M() => CancelAsync();")]
    [InlineData("async Task<Result> M() => await CancelAsync();")]
    [InlineData("Task<Result> M() { Func<Task<Result>> run = CancelAsync; return run(); }")]
    [InlineData("Task<Result<Order>> M() { var run = () => FindAsync(); return run(); }")]
    [InlineData(
        "async Task M() { await SaveAsync(); await CountAsync(); SaveAsync(); Run(() => Cancel().ThrowIfFailed()); }"
    )]
    [InlineData("Task M() => RunAsync(() => CountAsync());")]
    [InlineData("Task M() => RunAsync(CountAsync);")]
    [InlineData("Task M() => RunAsync(() => SaveAsync());")]
    [InlineData("static T Same<T>(T value) => value; static void M(Result result) { Same(result); }")]
    [InlineData("async Task M() { var a = CancelAsync(); await a; (await a).ThrowIfFailed(); }")]
    [InlineData("async Task M(Task<Result> a) { await a.WaitAsync(TimeSpan.Zero); (await a).ThrowIfFailed(); }")]
    [InlineData("async Task M(Task<Result> a, Task<Result> b) { await Task.WhenAny(a, b); }")]
    [InlineData("static void Fire(Task task) { } void M() { var a = CancelAsync(); Fire(a); }")]
    [InlineData("Task M(bool save) => save ? SaveAsync() : CountAsync();")]
    [InlineData(_Pending + "async Task M() { await (_pending ?? Task.CompletedTask); }")]
    [InlineData(_Pending + "async Task M() { await (_pending ?? Task.CompletedTask).ConfigureAwait(false); }")]
    [InlineData(_Pending + "async Task M() { await (_pending?.WaitAsync(TimeSpan.Zero) ?? Task.CompletedTask); }")]
    [InlineData(_Pending + "async Task M() { await (_pending ??= CancelAsync()); }")]
    [InlineData(_Pending + "Task M() => _pending ?? Task.CompletedTask;")]
    [InlineData(_Pending + "async Task M(bool a, Task<Result>[] b) { await (a ? b[0] : _pending!); }")]
    [InlineData(
        "async Task M(bool flag) { var a = CancelAsync(); await (flag ? a : Task.CompletedTask); if (flag) (await a).ThrowIfFailed(); }"
    )]
    [InlineData(_Fire + "void M(bool flag) { var a = CancelAsync(); Fire(flag ? a : Task.CompletedTask); }")]
    [InlineData("static T Same<T>(T value) => value; async Task M(Task<Result> a) { await Same(a); }")]
    [InlineData("static void M(Result? result) { Headless.Checks.Argument.IsNotNull(result); }")]
    [InlineData("static void M(Result<Order>? result) { Headless.Checks.Argument.IsNotNull(result); }")]
    public async Task should_stay_silent_when_the_result_is_read_or_discarded(string member)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(member, AbortToken);

        diagnostics.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Task M(bool cancel) => cancel ? CancelAsync() : FindAsync();")]
    [InlineData("Task M(int kind) => kind switch { 0 => CancelAsync(), _ => FindAsync() };")]
    public async Task should_report_each_arm_when_every_arm_returns_a_result(string member)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(member, AbortToken);

        diagnostics.Select(diagnostic => diagnostic.Id).Should().Equal("HF3001", "HF3001");
    }

    [Theory]
    [InlineData("private readonly Job _job = new(); async Task M() { await _job.GetResult(); }", "GetResult")]
    [InlineData("static async Task M(Job job) { await job.GetResult(); job.Dispose(); }", "GetResult")]
    [InlineData("static async Task M(Job job) { await job.WaitAsync().ConfigureAwait(false); }", "WaitAsync")]
    [InlineData(_Fire + "static void M(Job job) { Fire(job.GetResult()); }", "GetResult")]
    public async Task should_treat_a_method_named_like_a_task_member_as_any_other_call(string member, string source)
    {
        const string job = """
            public sealed class Job
            {
                public Task<Result> GetResult() => Task.FromResult(Result.Success);
                public Task<Result> WaitAsync() => Task.FromResult(Result.Success);
                public void Dispose() { }
            }

            """;

        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(job + member, AbortToken);

        diagnostics
            .Should()
            .ContainSingle()
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .StartWith($"'{source}' returns 'Result'");
    }

    [Fact]
    public async Task should_report_a_result_made_inside_a_guard_clause()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(
            "static T Same<T>(T value) => value; async Task M() { Same(await FindAsync()); }",
            AbortToken
        );

        diagnostics.Should().ContainSingle();
    }

    [Theory]
    [InlineData("Cancel()", "ThrowIfFailed()")]
    [InlineData("FindAsync()", "GetValueOrThrow()")]
    public async Task should_name_the_member_that_throws_the_error(string call, string expected)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync($"void M() {{ {call}; }}", AbortToken);

        diagnostics
            .Should()
            .ContainSingle()
            .Which.GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain($"call {expected}")
            .And.Contain("'_ ='");
    }

    [Theory]
    [InlineData("IEmailSender sender, SendSingleEmailRequest request", "SendAsync(request)", "SendSingleEmailResponse")]
    [InlineData(
        "IBatchEmailSender sender, SendBatchEmailRequest request",
        "SendBatchAsync(request)",
        "SendBatchEmailResponse"
    )]
    [InlineData("ISmsSender sender, SendSingleSmsRequest request", "SendAsync(request)", "SendSingleSmsResponse")]
    [InlineData("IBulkSmsSender sender, SendBulkSmsRequest request", "SendBulkAsync(request)", "SendBulkSmsResponse")]
    [InlineData(
        "IPushNotificationService sender, PushNotificationRequest request",
        """SendToDeviceAsync("device", request)""",
        "PushNotificationResponse"
    )]
    [InlineData(
        "IPushNotificationService sender, PushNotificationRequest request",
        """SendMulticastAsync(["device"], request)""",
        "BatchPushNotificationResponse"
    )]
    [InlineData(
        "Headless.PushNotifications.Firebase.IFcmPushNotificationService sender, Headless.PushNotifications.Firebase.FcmMessage request",
        """SendAsync("fid", request)""",
        "FcmSendResult"
    )]
    [InlineData(
        "Headless.PushNotifications.Firebase.IFcmPushNotificationService sender, Headless.PushNotifications.Firebase.FcmMessage request",
        """SendMulticastAsync(["fid"], request)""",
        "FcmBatchSendResult"
    )]
    [InlineData(
        "Headless.PushNotifications.Apns.IApnsPushNotificationService sender, Headless.PushNotifications.Apns.ApnsNotification request",
        """SendAsync("token", request)""",
        "ApnsSendResult"
    )]
    [InlineData(
        "Headless.PushNotifications.Apns.IApnsPushNotificationService sender, Headless.PushNotifications.Apns.ApnsNotification request",
        """SendMulticastAsync(["token"], request)""",
        "ApnsBatchSendResult"
    )]
    [InlineData(
        "Task<Headless.PushNotifications.Apns.ApnsBroadcastResult> sender",
        "WaitAsync(TimeSpan.Zero)",
        "ApnsBroadcastResult"
    )]
    public async Task should_report_an_ignored_send_and_accept_a_discard(
        string parameters,
        string call,
        string response
    )
    {
        var ignored = await AnalyzerHarness.AnalyzeMembersAsync(
            $"static async Task M({parameters}) {{ await sender.{call}; }}",
            AbortToken
        );
        var discarded = await AnalyzerHarness.AnalyzeMembersAsync(
            $"static async Task M({parameters}) {{ _ = await sender.{call}; }}",
            AbortToken
        );

        var diagnostic = ignored.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3001");
        diagnostic.GetMessage(CultureInfo.InvariantCulture).Should().Contain($"returns '{response}'");
        discarded.Should().BeEmpty();
    }

    [Theory]
    [InlineData("await sender.Received(1).SendAsync(request);")]
    [InlineData(
        "await NSubstitute.ReceivedExtensions.ReceivedExtensions.Received(sender, NSubstitute.ReceivedExtensions.Quantity.Exactly(2)).SendAsync(request);"
    )]
    [InlineData("await sender.DidNotReceiveWithAnyArgs().SendAsync(request).ConfigureAwait(false);")]
    [InlineData("sender.When(x => x.SendAsync(request)).Do(_ => { });")]
    [InlineData("Received.InOrder(async () => { await sender.SendAsync(request); });")]
    public async Task should_stay_silent_when_a_substitute_is_set_up_or_verified(string statement)
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(
            $"static async Task M(IEmailSender sender, SendSingleEmailRequest request) {{ await Task.Yield(); {statement} }}",
            AbortToken
        );

        diagnostics.Should().BeEmpty();
    }

    [Fact]
    public async Task should_report_a_substitute_that_is_called_as_the_real_sender()
    {
        var diagnostics = await AnalyzerHarness.AnalyzeMembersAsync(
            "static async Task M(SendSingleEmailRequest request) { await Substitute.For<IEmailSender>().SendAsync(request); }",
            AbortToken
        );

        diagnostics.Should().ContainSingle();
    }

    [Fact]
    public async Task should_report_an_ignored_consumer_type_marked_with_must_use()
    {
        const string source = """
            [MustUse("check IsAccepted before continuing")]
            public readonly record struct PaymentDecision(bool IsAccepted);

            public sealed class UnmarkedDecision;

            public abstract class Billing
            {
                protected abstract PaymentDecision Charge();
                protected abstract Task<PaymentDecision> ChargeAsync();
                protected abstract UnmarkedDecision Peek();
                protected static Task RunAsync(Func<Task> operation) => operation();

                void IgnoredSync() { Charge(); }
                async Task IgnoredAsync() { await ChargeAsync(); }
                Task PassedAsPlainTask() => RunAsync(() => ChargeAsync());

                void Handled() { var decision = Charge(); _ = decision.IsAccepted; }
                void Discarded() { _ = Charge(); }
                async Task DiscardedAsync() { _ = await ChargeAsync(); }
                void Unmarked() { Peek(); }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(3);
        diagnostics.Should().OnlyContain(d => d.Id == "HF3001");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Charge' returns 'PaymentDecision'")
            .And.Contain("check IsAccepted before continuing");
        diagnostics[1]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'ChargeAsync' returns 'PaymentDecision'")
            .And.Contain("this statement drops it");
        diagnostics[2]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'ChargeAsync' returns 'PaymentDecision'")
            .And.Contain("passing it on as a plain Task drops it");
    }

    [Fact]
    public async Task should_report_an_ignored_consumer_method_marked_with_must_use()
    {
        const string source = """
            public abstract class Calculator
            {
                [MustUse("use the normalized amount")]
                protected abstract decimal Normalize(decimal amount);

                [MustUse]
                protected abstract Task<int> ComputeAsync();

                protected abstract int Unmarked();
                protected static Task RunAsync(Func<Task> operation) => operation();

                void IgnoredSync() { Normalize(10m); }
                async Task IgnoredAsync() { await ComputeAsync(); }
                Task PassedAsPlainTask() => RunAsync(ComputeAsync);

                void Handled() { var n = Normalize(10m); _ = n; }
                void Discarded() { _ = Normalize(10m); }
                async Task DiscardedAsync() { _ = await ComputeAsync(); }
                void UnmarkedCall() { Unmarked(); }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(3);
        diagnostics.Should().OnlyContain(d => d.Id == "HF3001");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Normalize' returns 'decimal'")
            .And.Contain("use the normalized amount");
        diagnostics[1]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'ComputeAsync' returns 'int'")
            .And.Contain("use the returned value");
        diagnostics[2]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'ComputeAsync' returns 'int'")
            .And.Contain("passing it on as a plain Task drops it");
    }

    [Fact]
    public async Task should_honor_must_use_inherited_from_base_classes_and_interfaces()
    {
        const string source = """
            [MustUse("check the base outcome")]
            public abstract class BaseOutcome;
            public sealed class DerivedOutcome : BaseOutcome;

            [MustUse("check the interface outcome")]
            public interface IOutcomeContract;
            public sealed class ConcreteOutcome : IOutcomeContract;

            public interface IGenericOutcome<T>;

            [MustUse("inspect the generic outcome")]
            public interface IMarkedGeneric<T>;
            public sealed class ClosedGenericOutcome : IMarkedGeneric<int>;

            public abstract class Caller
            {
                protected abstract DerivedOutcome GetDerived();
                protected abstract ConcreteOutcome GetConcrete();
                protected abstract ClosedGenericOutcome GetClosed();
                protected abstract DerivedOutcome? GetNullableDerived();
                protected abstract T GetConstrained<T>() where T : BaseOutcome;

                void IgnoredAll()
                {
                    GetDerived();
                    GetConcrete();
                    GetClosed();
                    GetNullableDerived();
                    GetConstrained<DerivedOutcome>();
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(5);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the base outcome");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the interface outcome");
        diagnostics[2].GetMessage(CultureInfo.InvariantCulture).Should().Contain("inspect the generic outcome");
        diagnostics[3].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the base outcome");
        diagnostics[4].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the base outcome");
    }

    [Fact]
    public async Task should_honor_must_use_on_overridden_and_interface_methods()
    {
        const string source = """
            public abstract class BaseService
            {
                [MustUse("check the base return value")]
                public virtual int Compute() => 1;
            }

            public sealed class DerivedService : BaseService
            {
                public override int Compute() => 2;
            }

            public interface IWorkContract<T>
            {
                [MustUse("check the interface return value")]
                T Run(T input);
            }

            public sealed class WorkImpl : IWorkContract<string>
            {
                public string Run(string input) => input;
            }

            public sealed class ExplicitWorkImpl : IWorkContract<int>
            {
                int IWorkContract<int>.Run(int input) => input;
            }

            public class VirtualWorkBase : IWorkContract<string>
            {
                public virtual string Run(string input) => input;
            }

            public sealed class VirtualWorkDerived : VirtualWorkBase
            {
                public override string Run(string input) => input + "!";
            }

            public static class Caller
            {
                public static void Call(
                    DerivedService derived,
                    WorkImpl impl,
                    IWorkContract<int> explicitContract,
                    VirtualWorkDerived inheritedInterfaceImpl
                )
                {
                    derived.Compute();
                    impl.Run("a");
                    explicitContract.Run(1);
                    inheritedInterfaceImpl.Run("b");
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(4);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the base return value");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the interface return value");
        diagnostics[2].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the interface return value");
        diagnostics[3].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check the interface return value");
    }

    [Fact]
    public async Task should_honor_must_use_on_extension_and_generic_methods_and_stay_silent_on_fluent_chains()
    {
        const string source = """
            public sealed class Builder
            {
                public Builder Add(string item) => this;
            }

            public static class QueryExtensions
            {
                [MustUse("assign or enumerate the returned sequence")]
                public static IEnumerable<T> FilterNonEmpty<T>(this IEnumerable<T> items) => items;
            }

            public static class Caller
            {
                public static void Ignored(IEnumerable<string> items)
                {
                    items.FilterNonEmpty();
                }

                public static void Used(IEnumerable<string> items, Builder builder)
                {
                    var filtered = items.FilterNonEmpty();
                    _ = filtered;
                    builder.Add("a").Add("b");
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        var diagnostic = diagnostics.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("HF3001");
        diagnostic
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'FilterNonEmpty' returns 'IEnumerable<string>'")
            .And.Contain("assign or enumerate the returned sequence");
    }

    [Fact]
    public async Task should_prefer_method_guidance_over_type_guidance_and_ignore_void_marked_methods()
    {
        const string source = """
            [MustUse("check type guidance")]
            public readonly record struct Outcome(bool Ok);

            public abstract class Service
            {
                [MustUse("check method guidance")]
                protected abstract Outcome OverrideGuidance();

                [MustUse]
                protected abstract Outcome BareMethodMark();

                [MustUse("ignored on void")]
                protected abstract void VoidMarked();

                [MustUse("ignored on plain task")]
                protected abstract Task PlainTaskMarkedAsync();

                async Task Call()
                {
                    OverrideGuidance();
                    BareMethodMark();
                    VoidMarked();
                    await PlainTaskMarkedAsync();
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(2);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check method guidance");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("check type guidance");
    }

    [Fact]
    public async Task should_report_ignored_nullable_struct_marked_with_must_use()
    {
        const string source = """
            public abstract class Service
            {
                protected abstract Result? TryCancel();
                protected abstract Task<Result?> TryCancelAsync();

                async Task Call()
                {
                    TryCancel();
                    await TryCancelAsync();
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(2);
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("ThrowIfFailed()");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("ThrowIfFailed()");
    }

    [Fact]
    public async Task should_report_a_marked_generic_pass_through_method_and_extension_block_method()
    {
        const string source = """
            public static class QueryHelpers
            {
                [MustUse("assign or enumerate the returned query.")]
                public static TQuery Filter<TQuery>(this TQuery query, bool active) => query;

                extension(string value)
                {
                    [MustUse("use the normalized string")]
                    public string NormalizeKey() => value.Trim();
                }
            }

            public static class Caller
            {
                public static void Ignored(string query)
                {
                    query.Filter(true);
                    query.NormalizeKey();
                }

                public static string Used(string query)
                {
                    return query.Filter(true).NormalizeKey();
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(2);
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Filter' returns 'string'")
            .And.Contain("assign or enumerate the returned query, or write '_ ='");
        diagnostics[1]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'NormalizeKey' returns 'string'")
            .And.Contain("use the normalized string");
    }

    [Fact]
    public async Task should_handle_arms_plumbing_conditional_access_and_substitutes_for_marked_methods()
    {
        const string source = """
            public interface IWorker
            {
                [MustUse("read the token")]
                Task<string> IssueAsync();
            }

            public static class Caller
            {
                static void Fire(Task task) { }

                public static async Task ReportedAsync(IWorker? worker, bool flag)
                {
                    if (worker is not null)
                    {
                        await (flag ? worker.IssueAsync() : Task.CompletedTask).ConfigureAwait(false);
                        await worker.IssueAsync().WaitAsync(TimeSpan.Zero);
                        Fire(worker.IssueAsync());
                    }

                    _ = worker?.IssueAsync();
                    worker?.IssueAsync();
                }

                public static async Task MockedAsync(IWorker worker)
                {
                    await worker.Received(1).IssueAsync();
                    worker.When(x => x.IssueAsync()).Do(_ => { });
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(4);
        diagnostics.Should().OnlyContain(d => d.Id == "HF3001");
        diagnostics[0].GetMessage(CultureInfo.InvariantCulture).Should().Contain("this statement drops it");
        diagnostics[1].GetMessage(CultureInfo.InvariantCulture).Should().Contain("this statement drops it");
        diagnostics[2]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("passing it on as a plain Task drops it");
        diagnostics[3].GetMessage(CultureInfo.InvariantCulture).Should().Contain("this statement drops it");
    }

    [Fact]
    public async Task should_honor_must_use_on_static_interface_methods_called_on_implementing_type()
    {
        const string source = """
            public interface IParser<TSelf>
                where TSelf : IParser<TSelf>
            {
                [MustUse("use the parsed token")]
                static abstract TSelf Parse(string input);

                [MustUse("use the default token")]
                static virtual TSelf Default() => TSelf.Parse("");
            }

            public sealed class Token : IParser<Token>
            {
                public static Token Parse(string input) => new();
                public static Token Default() => new();
                public static int Unmarked() => 1;
            }

            public static class Caller
            {
                public static void CallConcrete()
                {
                    Token.Parse("x");
                    Token.Default();
                    Token.Unmarked();
                }

                public static void CallConstrained<T>()
                    where T : IParser<T>
                {
                    T.Parse("x");
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(3);
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Parse' returns 'Token'")
            .And.Contain("use the parsed token");
        diagnostics[1]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Default' returns 'Token'")
            .And.Contain("use the default token");
        diagnostics[2]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Parse' returns 'T'")
            .And.Contain("use the parsed token");
    }

    [Fact]
    public async Task should_honor_must_use_when_derived_class_satisfies_interface_via_inherited_base_method()
    {
        const string source = """
            public interface IWork
            {
                [MustUse("check the work output")]
                string Run();

                [MustUse("await and check the async work output")]
                Task<string> RunAsync();
            }

            public interface IGenericWork<T>
            {
                [MustUse("check the generic output")]
                T Execute(T value);
            }

            public class BaseWork
            {
                public string Run() => "";
                public Task<string> RunAsync() => Task.FromResult("");
            }

            public sealed class DerivedWork : BaseWork, IWork;

            public class BaseGenericWork<T>
            {
                public T Execute(T value) => value;
            }

            public sealed class DerivedGenericWork<T> : BaseGenericWork<T>, IGenericWork<T>;

            public static class Caller
            {
                static Task ForwardAsync(Func<Task> op) => op();

                public static Task Call(
                    DerivedWork derived,
                    DerivedWork? maybeDerived,
                    BaseWork baseOnly,
                    DerivedGenericWork<int> genericDerived
                )
                {
                    derived.Run();
                    maybeDerived?.Run();
                    genericDerived.Execute(1);
                    baseOnly.Run();

                    return ForwardAsync(derived.RunAsync);
                }
            }
            """;

        var diagnostics = await AnalyzerHarness.AnalyzeAsync(source, AbortToken);

        diagnostics.Should().HaveCount(4);
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Run' returns 'string'")
            .And.Contain("check the work output");
        diagnostics[1]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Run' returns 'string'")
            .And.Contain("check the work output");
        diagnostics[2]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'Execute' returns 'int'")
            .And.Contain("check the generic output");
        diagnostics[3]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain("'RunAsync' returns 'string'")
            .And.Contain("await and check the async work output");
    }
}
