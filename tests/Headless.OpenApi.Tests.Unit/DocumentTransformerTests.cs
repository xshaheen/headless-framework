// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Api;
using Headless.OpenApi;
using Headless.Testing.Tests;
using Microsoft.OpenApi;

namespace Tests;

/// <summary>The document transformers driven directly, for documents the native generator does not produce.</summary>
public sealed class DocumentTransformerTests : TestBase
{
    [Fact]
    public async Task should_keep_a_description_an_earlier_transformer_wrote()
    {
        var document = new OpenApiDocument { Info = new OpenApiInfo { Description = "Mine" } };

        await new DocumentInfoTransformer().TransformAsync(document, TransformerContexts.Document(), AbortToken);

        document.Info.Description.Should().Be("Mine");
    }

    [Fact]
    public async Task should_use_the_entry_product_and_response_conventions_without_a_host_environment()
    {
        var document = new OpenApiDocument { Info = null! };

        await new DocumentInfoTransformer().TransformAsync(document, TransformerContexts.Document(), AbortToken);

        document.Info.Title.Should().Be("Headless OpenApi Tests Unit API");
        document.Info.Description.Should().Contain("## Success Response");
    }

    [Fact]
    public async Task should_number_every_repeat_of_an_operation_id_uniquely()
    {
        var operations = new[] { "Find", "Find", "Find", "Other" }
            .Select(id => new OpenApiOperation { OperationId = id })
            .ToArray();
        var document = new OpenApiDocument { Paths = [] };

        for (var i = 0; i < operations.Length; i++)
        {
            document.Paths[$"/path{i}"] = new OpenApiPathItem
            {
                Operations = new Dictionary<HttpMethod, OpenApiOperation> { [HttpMethod.Get] = operations[i] },
            };
        }

        await new OperationIdDeduplicationTransformer().TransformAsync(
            document,
            TransformerContexts.Document(),
            AbortToken
        );

        operations.Select(operation => operation.OperationId).Should().Equal("Find", "Find2", "Find3", "Other");
    }

    [Fact]
    public async Task should_keep_an_explicit_operation_id_when_a_derived_id_before_it_repeats_it()
    {
        var derived = new OpenApiOperation { OperationId = "Find" };
        var pinned = await _ExplicitAsync("Find");
        var document = _Document(derived, pinned);

        await new OperationIdDeduplicationTransformer().TransformAsync(
            document,
            TransformerContexts.Document(),
            AbortToken
        );

        pinned.OperationId.Should().Be("Find");
        derived.OperationId.Should().Be("Find2");
    }

    [Fact]
    public async Task should_refuse_two_explicit_operation_ids_that_repeat_in_one_document()
    {
        var document = _Document(await _ExplicitAsync("Find"), await _ExplicitAsync("Find"));

        var act = () =>
            new OperationIdDeduplicationTransformer().TransformAsync(
                document,
                TransformerContexts.Document(),
                AbortToken
            );

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should()
            .Contain("'Find' on GET /path0, GET /path1");
    }

    private static OpenApiDocument _Document(params OpenApiOperation[] operations)
    {
        var document = new OpenApiDocument { Paths = [] };

        for (var i = 0; i < operations.Length; i++)
        {
            document.Paths[$"/path{i}"] = new OpenApiPathItem
            {
                Operations = new Dictionary<HttpMethod, OpenApiOperation> { [HttpMethod.Get] = operations[i] },
            };
        }

        return document;
    }

    // The operation transformer is what marks an id as explicit, so the fixture runs it rather than forging the mark.
    private static async Task<OpenApiOperation> _ExplicitAsync(string operationId)
    {
        var operation = new OpenApiOperation();

        await new OperationIdTransformer().TransformAsync(
            operation,
            TransformerContexts.Operation(
                TransformerContexts.Description("GET", "orders", new OperationIdAttribute(operationId))
            ),
            AbortToken
        );

        return operation;
    }

    [Fact]
    public async Task should_accept_a_document_without_paths()
    {
        var document = new OpenApiDocument { Paths = null! };

        var act = () =>
            new OperationIdDeduplicationTransformer().TransformAsync(
                document,
                TransformerContexts.Document(),
                AbortToken
            );

        await act.Should().NotThrowAsync();
    }
}
