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
        diagnostic.Id.Should().Be("HF3002");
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
}
