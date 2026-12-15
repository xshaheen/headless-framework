// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Headless.Api.Resources;
using Headless.Primitives;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Adds the <c>x-headless-idempotency</c> and <c>x-headless-problem-codes</c> extensions to each operation, from the
/// endpoint metadata the runtime features read: <see cref="RequireIfMatchAttribute"/>, the idempotency key and response
/// codes of <see cref="HttpContractMetadata"/>, and the endpoint's own <see cref="ProducesErrorCodeAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// An operation with no such metadata gets no problem codes: a code the endpoint did not declare is never guessed.
/// </para>
/// <para>
/// A declared code whose status the operation does not document yet adds that response, so it runs before
/// <see cref="ProblemDetailsTransformer"/>, which types its body.
/// </para>
/// </remarks>
internal sealed class ClientSemanticsTransformer : IOpenApiOperationTransformer
{
    private static readonly ProblemCode _IfMatchInvalid = new(
        StatusCodes.Status400BadRequest,
        GeneralErrors.Codes.IfMatchInvalid
    );

    private static readonly ProblemCode _IfNoneMatchInvalid = new(
        StatusCodes.Status400BadRequest,
        GeneralErrors.Codes.IfNoneMatchInvalid
    );

    private static readonly ProblemCode _IfMatchRequired = new(
        StatusCodes.Status428PreconditionRequired,
        GeneralErrors.Codes.IfMatchRequired
    );

    private static readonly ProblemCode _PreconditionFailed = new(
        StatusCodes.Status412PreconditionFailed,
        ApiResultErrorCodes.PreconditionFailed
    );

    public Task TransformAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var metadata = context.Description.GetEndpointMetadata();
        var codes = new SortedSet<ProblemCode>();

        if (IfMatchTransformer.GetRequirement(context.Description) is { } requirement)
        {
            codes.Add(_IfMatchInvalid);
            codes.Add(_IfMatchRequired);
            codes.Add(_PreconditionFailed);

            if (requirement.AllowCreateOnly)
            {
                codes.Add(_IfNoneMatchInvalid);
            }
        }

        HttpRequestHeaderDescription? idempotencyKey = null;

        foreach (var contract in metadata.OfType<HttpContractMetadata>())
        {
            idempotencyKey = contract.IdempotencyKey ?? idempotencyKey;

            foreach (var response in contract.Responses)
            {
                foreach (var code in response.ErrorCodes)
                {
                    codes.Add(new ProblemCode(response.StatusCode, code));
                }
            }
        }

        foreach (var declared in metadata.OfType<ProducesErrorCodeAttribute>())
        {
            codes.Add(new ProblemCode(declared.StatusCode, declared.Code));
        }

        _AddDeclaredResponses(operation, metadata);

        if (idempotencyKey is not null)
        {
            _SetExtension(
                operation,
                ClientSemanticExtensions.Idempotency,
                new JsonObject { ["header"] = idempotencyKey.Name, ["required"] = idempotencyKey.Required }
            );
        }

        if (codes.Count > 0)
        {
            var list = new JsonArray();

            foreach (var code in codes)
            {
                list.Add(new JsonObject { ["status"] = code.Status, ["code"] = code.Code });
            }

            _SetExtension(operation, ClientSemanticExtensions.ProblemCodes, list);
        }

        return Task.CompletedTask;
    }

    // An endpoint that declares a code answers a problem response at that status, so the document must show it.
    private static void _AddDeclaredResponses(OpenApiOperation operation, IReadOnlyList<object> metadata)
    {
        var declared = metadata
            .OfType<ProducesErrorCodeAttribute>()
            .GroupBy(attribute => attribute.StatusCode)
            .ToList();

        if (declared.Count == 0)
        {
            return;
        }

        var responses = operation.Responses ??= [];

        foreach (var group in declared)
        {
            var codes = string.Join(", ", group.Select(entry => entry.Code).Distinct(StringComparer.Ordinal));

            responses.TryAdd(
                group.Key.ToString(CultureInfo.InvariantCulture),
                new OpenApiResponse { Description = $"{ReasonPhrases.GetReasonPhrase(group.Key)} ({codes})." }
            );
        }
    }

    private static void _SetExtension(OpenApiOperation operation, string name, JsonNode value)
    {
        (operation.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal))[name] =
            new JsonNodeExtension(value);
    }

    private readonly record struct ProblemCode(int Status, string Code) : IComparable<ProblemCode>
    {
        public int CompareTo(ProblemCode other)
        {
            var byStatus = Status.CompareTo(other.Status);

            return byStatus != 0 ? byStatus : string.CompareOrdinal(Code, other.Code);
        }
    }
}
