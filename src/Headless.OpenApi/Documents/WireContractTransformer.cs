// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;

namespace Headless.OpenApi;

/// <summary>
/// Publishes the wire contract of the running application at the document root: <c>x-headless-error-codes</c>,
/// <c>x-headless-message-codes</c> (when generated message catalogs are present), and <c>x-headless-headers</c>.
/// </summary>
/// <remarks>
/// Reads every generated resource catalog registered via <see cref="Headless.Primitives.ResourceCatalogAttribute"/> and
/// every public <c>*ErrorCodes</c> class in the assemblies loaded when the document is generated, plus
/// <see cref="HeadlessOpenApiOptions.ErrorCodeAssemblies"/>. Any error code declared on an endpoint via
/// <see cref="ProducesErrorCodeAttribute"/> also joins <c>x-headless-error-codes</c> so every code an operation lists in
/// <c>x-headless-problem-codes</c> appears in the document catalog.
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
        var assemblies = AppDomain.CurrentDomain.GetAssemblies().Concat(options.ErrorCodeAssemblies).ToList();

        var errorCodes = HeadlessWireContract.ReadErrorCodes(assemblies);
        var declaredCodes = context
            .DescriptionGroups.SelectMany(group => group.Items)
            .SelectMany(description => description.GetEndpointMetadata().OfType<ProducesErrorCodeAttribute>())
            .Select(attribute => attribute.Code)
            .Distinct(StringComparer.Ordinal);

        var mergedErrorCodes = _MergeDeclaredCodes(errorCodes, declaredCodes);
        var messageCodes = HeadlessWireContract.ReadMessageCodes(assemblies);

        var extensions = document.Extensions ??= new Dictionary<string, IOpenApiExtension>(StringComparer.Ordinal);

        extensions[ClientSemanticExtensions.ErrorCodes] = new JsonNodeExtension(_ErrorCodes(mergedErrorCodes));

        if (messageCodes.Count > 0)
        {
            extensions[ClientSemanticExtensions.MessageCodes] = new JsonNodeExtension(_MessageCodes(messageCodes));
        }

        extensions[ClientSemanticExtensions.Headers] = new JsonNodeExtension(
            _Headers(HeadlessWireContract.ReadHeaders())
        );

        return Task.CompletedTask;
    }

    private static IReadOnlyList<WireErrorCode> _MergeDeclaredCodes(
        IReadOnlyList<WireErrorCode> discovered,
        IEnumerable<string> declaredCodes
    )
    {
        var byCode = discovered.ToDictionary(entry => entry.Code, StringComparer.Ordinal);
        var added = false;

        foreach (var code in declaredCodes)
        {
            if (byCode.TryAdd(code, new WireErrorCode(code, [])))
            {
                added = true;
            }
        }

        return added ? [.. byCode.Values.OrderBy(entry => entry.Code, StringComparer.Ordinal)] : discovered;
    }

    private static JsonArray _ErrorCodes(IReadOnlyList<WireErrorCode> codes)
    {
        var table = new JsonArray();

        foreach (var code in codes)
        {
            table.Add(new JsonObject { ["code"] = code.Code, ["constants"] = _Constants(code.Constants) });
        }

        return table;
    }

    private static JsonArray _MessageCodes(IReadOnlyList<WireMessageCode> codes)
    {
        var table = new JsonArray();

        foreach (var code in codes)
        {
            table.Add(new JsonObject { ["code"] = code.Code, ["constants"] = _Constants(code.Constants) });
        }

        return table;
    }

    private static JsonArray _Constants(IReadOnlyList<WireCodeConstant> constants)
    {
        var array = new JsonArray();

        foreach (var constant in constants)
        {
            array.Add(
                new JsonObject
                {
                    ["package"] = constant.Package,
                    ["type"] = constant.TypeName,
                    ["group"] = constant.Group,
                    ["name"] = constant.Name,
                }
            );
        }

        return array;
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
