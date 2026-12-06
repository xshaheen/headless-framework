// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Net;
using System.Text;
using Headless.Testing;
using Headless.Testing.Tests;

namespace Tests.Helpers;

public sealed class StubHttpMessageHandlerTests : TestBase
{
    [Fact]
    public async Task should_capture_method_uri_headers_and_body_without_consuming_request_content()
    {
        string? bodySeenByHandler = null;
        using var handler = new StubHttpMessageHandler(
            async (req, ct) =>
            {
                bodySeenByHandler = req.Content is null ? null : await req.Content.ReadAsStringAsync(ct);

                return new HttpResponseMessage(HttpStatusCode.Created)
                {
                    Content = new StringContent("""{"ok":true}""", Encoding.UTF8, "application/json"),
                };
            }
        );
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };

        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/orders");
        request.Headers.Add("X-Trace-Id", "trace-42");
        request.Content = new StringContent("""{"amount":100}""", Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request, AbortToken);

        response.StatusCode.Should().Be(HttpStatusCode.Created);
        bodySeenByHandler.Should().Be("""{"amount":100}""");
        handler.CallCount.Should().Be(1);

        var recorded = handler.Requests.Should().ContainSingle().Subject;
        recorded.Method.Should().Be(HttpMethod.Post);
        recorded.RequestUri.Should().Be(new Uri("https://example.test/v1/orders"));
        recorded.Body.Should().Be("""{"amount":100}""");
        recorded.GetHeader("x-trace-id").Should().Be("trace-42");
        recorded.GetHeader("Content-Type").Should().Contain("application/json");
        recorded.GetHeader("X-Missing").Should().BeNull();

        handler.Clear();
        handler.CallCount.Should().Be(0);
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task should_answer_with_canned_status_and_body_and_support_sync_delegate()
    {
        using var canned = new StubHttpMessageHandler(HttpStatusCode.Accepted, """{"queued":true}""");
        using var cannedClient = new HttpClient(canned) { BaseAddress = new Uri("https://example.test") };

        using var res1 = await cannedClient.GetAsync(new Uri("/a", UriKind.Relative), AbortToken);
        using var res2 = await cannedClient.GetAsync(new Uri("/b", UriKind.Relative), AbortToken);

        res1.StatusCode.Should().Be(HttpStatusCode.Accepted);
        (await res1.Content.ReadAsStringAsync(AbortToken)).Should().Be("""{"queued":true}""");
        res2.StatusCode.Should().Be(HttpStatusCode.Accepted);
        canned.CallCount.Should().Be(2);
        canned.Requests[0].Body.Should().BeNull();

        using var emptyCanned = new StubHttpMessageHandler(HttpStatusCode.NoContent);
        using var emptyClient = new HttpClient(emptyCanned) { BaseAddress = new Uri("https://example.test") };
        using var resEmpty = await emptyClient.GetAsync(new Uri("/empty", UriKind.Relative), AbortToken);
        resEmpty.StatusCode.Should().Be(HttpStatusCode.NoContent);

        using var sync = new StubHttpMessageHandler(req => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(req.RequestUri!.AbsolutePath),
        });
        using var syncClient = new HttpClient(sync) { BaseAddress = new Uri("https://example.test") };
        using var resSync = await syncClient.GetAsync(new Uri("/ping", UriKind.Relative), AbortToken);
        (await resSync.Content.ReadAsStringAsync(AbortToken)).Should().Be("/ping");
    }

    [Fact]
    public async Task should_record_request_even_when_from_exception_throws()
    {
        using var fixedFault = StubHttpMessageHandler.FromException(new HttpRequestException("dns failed"));
        using var fixedClient = new HttpClient(fixedFault) { BaseAddress = new Uri("https://example.test") };

        var act1 = () => fixedClient.GetAsync(new Uri("/fail-1", UriKind.Relative), AbortToken);
        await act1.Should().ThrowAsync<HttpRequestException>().WithMessage("dns failed");
        fixedFault.CallCount.Should().Be(1);
        fixedFault.Requests.Should().ContainSingle().Which.RequestUri!.AbsolutePath.Should().Be("/fail-1");

        using var factoryFault = StubHttpMessageHandler.FromException(req => new TimeoutException(
            $"timed out on {req.RequestUri!.AbsolutePath}"
        ));
        using var factoryClient = new HttpClient(factoryFault) { BaseAddress = new Uri("https://example.test") };

        var act2 = () => factoryClient.GetAsync(new Uri("/fail-2", UriKind.Relative), AbortToken);
        await act2.Should().ThrowAsync<TimeoutException>().WithMessage("timed out on /fail-2");
        factoryFault.CallCount.Should().Be(1);
    }

    [Fact]
    public async Task should_replay_sequence_in_order_and_throw_when_exhausted()
    {
        using var handler = StubHttpMessageHandler.FromSequence(
            new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
            new HttpResponseMessage(HttpStatusCode.OK)
        );
        using var client = new HttpClient(handler) { BaseAddress = new Uri("https://example.test") };

        using var first = await client.GetAsync(new Uri("/retry", UriKind.Relative), AbortToken);
        using var second = await client.GetAsync(new Uri("/retry", UriKind.Relative), AbortToken);

        first.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        second.StatusCode.Should().Be(HttpStatusCode.OK);

        var thirdAct = () => client.GetAsync(new Uri("/retry", UriKind.Relative), AbortToken);
        await thirdAct.Should().ThrowAsync<InvalidOperationException>().WithMessage("*unexpected request*");
        handler.CallCount.Should().Be(3);
    }

    [Fact]
    public void should_reject_invalid_arguments()
    {
        var nullAsync = () =>
            new StubHttpMessageHandler((Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>)null!);
        var nullSync = () => new StubHttpMessageHandler((Func<HttpRequestMessage, HttpResponseMessage>)null!);
        var blankMediaType = () => new StubHttpMessageHandler(HttpStatusCode.OK, "{}", "  ");
        var nullEx = () => StubHttpMessageHandler.FromException((Exception)null!);
        var nullExFactory = () => StubHttpMessageHandler.FromException((Func<HttpRequestMessage, Exception>)null!);
        var nullSeq = () => StubHttpMessageHandler.FromSequence((HttpResponseMessage[])null!);
        var nullSeqItem = () => StubHttpMessageHandler.FromSequence(new HttpResponseMessage[] { null! });

        nullAsync.Should().Throw<ArgumentNullException>();
        nullSync.Should().Throw<ArgumentNullException>();
        blankMediaType.Should().Throw<ArgumentException>();
        nullEx.Should().Throw<ArgumentNullException>();
        nullExFactory.Should().Throw<ArgumentNullException>();
        nullSeq.Should().Throw<ArgumentNullException>();
        nullSeqItem.Should().Throw<ArgumentNullException>();
    }
}
