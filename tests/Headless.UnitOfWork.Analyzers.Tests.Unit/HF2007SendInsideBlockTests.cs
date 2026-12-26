// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Immutable;
using Headless.Testing.Tests;
using Microsoft.CodeAnalysis;

namespace Tests;

/// <summary>HF2007: an email, SMS, or push send, or an HTTP write, inside a block that can roll back or run again.</summary>
public sealed class HF2007SendInsideBlockTests : TestBase
{
    private const string _Usings = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Net.Http;
        using System.Net.Http.Json;
        using System.Threading;
        using System.Threading.Tasks;
        using Headless.Emails;
        using Headless.PushNotifications;
        using Headless.PushNotifications.Apns;
        using Headless.PushNotifications.Firebase;
        using Headless.Sms;
        using Headless.UnitOfWork;
        using Microsoft.EntityFrameworkCore;
        using NSubstitute;

        """;

    private const string _Email = "await emails.SendAsync(mail, token);";

    [Fact]
    public async Task should_not_report_a_check_of_a_mock()
    {
        (await _AnalyzeAsync("await emails.DidNotReceive().SendAsync(mail, token);")).Should().BeEmpty();
    }

    [Theory]
    [InlineData("await emails.SendAsync(mail, token);", "SendAsync")]
    [InlineData("await batch.SendBatchAsync(mails, token);", "SendBatchAsync")]
    [InlineData("await sms.SendAsync(text, token);", "SendAsync")]
    [InlineData("await bulk.SendBulkAsync(texts, token);", "SendBulkAsync")]
    [InlineData("await http.PostAsync(\"/charges\", null, token);", "PostAsync")]
    [InlineData("await http.PutAsync(\"/charges\", null, token);", "PutAsync")]
    [InlineData("await http.PatchAsync(\"/charges\", null, token);", "PatchAsync")]
    [InlineData("using var gone = await http.DeleteAsync(\"/charges/1\", token);", "DeleteAsync")]
    [InlineData("await http.PostAsJsonAsync(\"/charges\", 1, token);", "PostAsJsonAsync")]
    [InlineData("await http.SendAsync(new HttpRequestMessage(HttpMethod.Post, \"/charges\"), token);", "SendAsync")]
    [InlineData(
        "using var request = new HttpRequestMessage(HttpMethod.Delete, \"/charges/1\"); await http.SendAsync(request, token);",
        "SendAsync"
    )]
    [InlineData(
        "await http.SendAsync(new HttpRequestMessage { Method = HttpMethod.Post, RequestUri = new Uri(\"https://x\") }, token);",
        "SendAsync"
    )]
    [InlineData(
        "var request2 = new HttpRequestMessage { Method = HttpMethod.Put }; await http.SendAsync(request2, token);",
        "SendAsync"
    )]
    [InlineData(
        "await http.SendAsync(new HttpRequestMessage(new HttpMethod(\"POST\"), \"/charges\"), token);",
        "SendAsync"
    )]
    [InlineData(
        "await http.SendAsync(new HttpRequestMessage(HttpMethod.Parse(\"patch\"), \"/charges\"), token);",
        "SendAsync"
    )]
    [InlineData("http.Send(new HttpRequestMessage(HttpMethod.Post, \"/charges\"), token); await Task.Yield();", "Send")]
    [InlineData("if (token.CanBeCanceled) { await emails.SendAsync(mail, token); }", "SendAsync")]
    [InlineData("await Task.WhenAll(new[] { 1, 2 }.Select(_ => emails.SendAsync(mail, token).AsTask()));", "SendAsync")]
    [InlineData("await Notify(); async Task Notify() => await emails.SendAsync(mail, token);", "SendAsync")]
    public async Task should_report_a_send_inside_a_block(string body, string member)
    {
        var diagnostics = await _AnalyzeAsync(body);

        diagnostics.Should().ContainSingle();
        diagnostics[0].Id.Should().Be("HF2007");
        diagnostics[0]
            .GetMessage(CultureInfo.InvariantCulture)
            .Should()
            .Contain($"'{member}'")
            .And.Contain("'unit.Jobs'")
            .And.Contain("'unit.Outbox'");
    }

    [Theory]
    [InlineData("factory.RunAsync(db, async (_, token) => { CALL }, cancellationToken: ct)")]
    [InlineData("factory.RunAsync(db, (async (unit, token) => { CALL }), cancellationToken: ct)")]
    [InlineData(
        "factory.RunAsync(db, async delegate(IUnitOfWork unit, CancellationToken token) { CALL }, cancellationToken: ct)"
    )]
    [InlineData(
        "UnitOfWorkFactoryEntityFrameworkExtensions.RunAsync(factory, db, async (unit, token) => { CALL }, cancellationToken: ct)"
    )]
    public async Task should_report_in_every_spelling_of_a_block_with_a_transaction(string block) =>
        (await _AnalyzeBlockAsync(block, _Email)).Should().ContainSingle().Which.Id.Should().Be("HF2007");

    [Theory]
    // Reads.
    [InlineData("await http.GetAsync(\"/rates\", token);")]
    [InlineData("await http.SendAsync(new HttpRequestMessage(HttpMethod.Get, \"/rates\"), token);")]
    [InlineData("await http.SendAsync(new HttpRequestMessage { Method = HttpMethod.Get }, token);")]
    [InlineData("await http.SendAsync(new HttpRequestMessage(new HttpMethod(\"GET\"), \"/rates\"), token);")]
    // A request built out of sight could be either.
    [InlineData("await http.SendAsync(request, token);")]
    // After the transaction, when the unit runs its callbacks.
    [InlineData("unit.OnCompleted(async () => { await emails.SendAsync(mail); });")]
    [InlineData("unit.OnFailed(async failure => { await emails.SendAsync(mail); });")]
    [InlineData("unit.OnCompleted(Notify); async ValueTask Notify() => await emails.SendAsync(mail);")]
    [InlineData("unit.OnCompleted(() => Notify(1)); async ValueTask Notify(int id) => await emails.SendAsync(mail);")]
    // Kept for later, so nothing says it runs in the block.
    [InlineData("async Task Unused() => await emails.SendAsync(mail, token);")]
    [InlineData(
        "Func<Task> send = Notify; GC.KeepAlive(send); async Task Notify() => await emails.SendAsync(mail, token);"
    )]
    [InlineData("using var kept = Register(() => emails.SendAsync(mail, token).AsTask());")]
    [InlineData("later.Add(() => emails.SendAsync(mail, token).AsTask());")]
    [InlineData("Func<Task> send = () => emails.SendAsync(mail, token).AsTask(); GC.KeepAlive(send);")]
    // The block said that it must not run again, or has already rolled back.
    [InlineData("unit.PreventRetry(); await emails.SendAsync(mail, token);")]
    [InlineData("await emails.SendAsync(mail, token); unit.PreventRetry(\"sent\");")]
    [InlineData("if (token.CanBeCanceled) { await unit.RollbackAsync(); await emails.SendAsync(mail, token); }")]
    public async Task should_not_report_where_the_send_cannot_repeat_or_the_rule_cannot_tell(string body) =>
        (await _AnalyzeAsync(body)).Should().BeEmpty();

    [Theory]
    // This overload takes no database: it has no transaction and never runs again.
    [InlineData("factory.RunAsync(async (unit, token) => { CALL }, ct)")]
    // A lambda that receives no unit is no block.
    [InlineData("Task.Run(async () => { var token = ct; CALL }, ct)")]
    public async Task should_not_report_outside_a_block_with_a_transaction(string block) =>
        (await _AnalyzeBlockAsync(block, _Email)).Should().BeEmpty();

    [Fact]
    public async Task should_not_report_a_send_before_or_after_the_block()
    {
        var diagnostics = await _AnalyzeBlockAsync(
            "Around(async () => { var token = ct; CALL await factory.RunAsync(db, async (unit, _) => { await Task.Yield(); }, cancellationToken: ct); CALL })",
            _Email
        );

        diagnostics.Should().BeEmpty();
    }

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeAsync(string body) =>
        _AnalyzeBlockAsync("factory.RunAsync(db, async (unit, token) => { CALL }, cancellationToken: ct)", body);

    private static Task<ImmutableArray<Diagnostic>> _AnalyzeBlockAsync(string block, string body) =>
        AnalyzerHarness.AnalyzeAsync(
            _Usings
                + $$"""
                public sealed class Handler(
                    IUnitOfWorkFactory factory,
                    IEmailSender emails,
                    IBatchEmailSender batch,
                    ISmsSender sms,
                    IBulkSmsSender bulk,
                    HttpClient http
                )
                {
                    private static IDisposable Register(Func<Task> work) => throw new InvalidOperationException();

                    private static Task Around(Func<Task> work) => work();

                    public async Task Handle(
                        DbContext db,
                        SendSingleEmailRequest mail,
                        SendBatchEmailRequest mails,
                        SendSingleSmsRequest text,
                        SendBulkSmsRequest texts,
                        HttpRequestMessage request,
                        List<Func<Task>> later,
                        CancellationToken ct
                    )
                    {
                        await {{block.Replace("CALL", body, StringComparison.Ordinal)}};
                    }
                }
                """,
            AbortToken
        );
}
