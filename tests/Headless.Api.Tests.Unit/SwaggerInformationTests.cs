// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Headless.Api;
using Headless.Testing.Tests;

namespace Tests;

public sealed partial class SwaggerInformationTests : TestBase
{
    [Fact]
    public void should_show_the_error_shape_the_framework_writes_in_every_example()
    {
        var examples = JsonBlock
            .Matches(SwaggerInformation.ResponsesDescription)
            .Select(match => JsonNode.Parse(match.Groups["body"].Value)!.AsObject())
            .ToLookup(body => (int)body["status"]!);

        examples.Select(x => x.Key).Should().BeEquivalentTo([400, 401, 403, 404, 409, 422, 500]);

        foreach (var body in new[] { 400, 401, 403, 404, 409 }.SelectMany(status => examples[status]))
        {
            _ShouldBeAnError(body["error"]!);
            ((string?)body["error"]!["message"]).Should().Be((string?)body["detail"]);
            body.Should().NotContainKey("errors");
        }

        ((string?)examples[400].Single()["error"]!["code"]).Should().Be("g:invalid_request");

        foreach (var error in examples[422].Single()["errors"]!.AsObject().SelectMany(field => field.Value!.AsArray()))
        {
            _ShouldBeAnError(error!);
        }
    }

    private static void _ShouldBeAnError(JsonNode error)
    {
        error.AsObject().Select(x => x.Key).Should().BeSubsetOf(["code", "message", "params"]);
        ((string?)error["code"]).Should().NotBeNullOrEmpty();
        ((string?)error["message"]).Should().NotBeNullOrEmpty();
    }

    [GeneratedRegex("```json(?<body>.*?)```", RegexOptions.Singleline | RegexOptions.ExplicitCapture, 1000)]
    private static partial Regex JsonBlock { get; }
}
