// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Publishes the wire contract of the running application at the document root: <c>x-headless-error-codes</c>, every
/// error code it can answer with its statuses, and <c>x-headless-headers</c>, the header names a client branches on.
/// </summary>
/// <remarks>
/// The table reads every public <c>*ErrorCodes</c> class in the assemblies loaded when the document is generated, plus
/// <see cref="HeadlessOpenApiOptions.ErrorCodeAssemblies"/>, with <see cref="HeadlessWireContract"/>, the reader the
/// framework's <c>eng/wire-contract.json</c> is generated with, so each entry has that file's shape. Only a constant
/// marked <c>[ErrorCodeStatus]</c> joins, so an application adds its own codes by marking them, with no per-endpoint
/// declaration. The per-operation <c>x-headless-problem-codes</c> list only codes this table holds.
/// </remarks>
internal sealed class WireContractTransformer : IOpenApiDocumentTransformer
{
    public Task TransformAsync(
        OpenApiDocument document,
        OpenApiDocumentTransformerContext context,
        CancellationToken cancellationToken
    )
    {
        var options = context.ApplicationServices.GetRequiredService<IOptions<HeadlessOpenApiOptions>>().Value;
        var classes = HeadlessWireContract.FindErrorCodeClasses([
            .. AppDomain.CurrentDomain.GetAssemblies(),
            .. options.ErrorCodeAssemblies,
        ]);
        var extensions = document.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);

        extensions[ClientSemanticExtensions.ErrorCodes] = new JsonNodeExtension(
            _ErrorCodes(HeadlessWireContract.ReadErrorCodes(classes).Codes)
        );
        extensions[ClientSemanticExtensions.Headers] = new JsonNodeExtension(
            _Headers(HeadlessWireContract.ReadHeaders())
        );

        return Task.CompletedTask;
    }

    private static JsonArray _ErrorCodes(IReadOnlyList<WireErrorCode> codes)
    {
        var table = new JsonArray();

        foreach (var code in codes)
        {
            var statuses = new JsonArray();

            foreach (var status in code.Statuses)
            {
                statuses.Add(status);
            }

            var constants = new JsonArray();

            foreach (var constant in code.Constants)
            {
                constants.Add(
                    new JsonObject
                    {
                        ["package"] = constant.Package,
                        ["type"] = constant.TypeName,
                        ["name"] = constant.Name,
                    }
                );
            }

            table.Add(
                new JsonObject
                {
                    ["code"] = code.Code,
                    ["statuses"] = statuses,
                    ["fieldError"] = code.IsFieldError,
                    ["constants"] = constants,
                }
            );
        }

        return table;
    }

    private static JsonArray _Headers(IReadOnlyList<WireHeader> headers)
    {
        var table = new JsonArray();

        foreach (var header in headers)
        {
            table.Add(
                new JsonObject
                {
                    ["name"] = header.Name,
                    ["package"] = header.Package,
                    ["constant"] = header.Constant,
                }
            );
        }

        return table;
    }
}
