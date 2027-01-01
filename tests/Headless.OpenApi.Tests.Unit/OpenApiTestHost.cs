// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Mediator;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Serializer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tests;

/// <summary>Builds an in-memory host, serves its OpenAPI documents, and returns them parsed.</summary>
internal static class OpenApiTestHost
{
    /// <summary>Registers a handler no test calls, because mapping a request reads its response type from the handler.</summary>
    public static IServiceCollection AddUnusedHandler<TRequest, TResponse>(this IServiceCollection services)
        where TRequest : IRequest<TResponse>
        where TResponse : IResultFactory<TResponse>
    {
        return services.AddRequestHandler<TRequest, TResponse, UnusedHandler<TRequest, TResponse>>();
    }

    private sealed class UnusedHandler<TRequest, TResponse> : IRequestHandler<TRequest, TResponse>
        where TRequest : IRequest<TResponse>
        where TResponse : IResultFactory<TResponse>
    {
        public ValueTask<TResponse> HandleAsync(TRequest request, CancellationToken cancellationToken) =>
            throw new NotSupportedException("Reading a document sends no request.");
    }

    public static async Task<JsonNode> GetDocumentAsync(
        Action<WebApplicationBuilder> configureServices,
        Action<WebApplication> mapEndpoints,
        string documentName,
        CancellationToken cancellationToken,
        Action<WebApplication>? configurePipeline = null
    )
    {
        var documents = await GetDocumentsAsync(
            configureServices,
            mapEndpoints,
            [documentName],
            cancellationToken,
            configurePipeline
        );

        return documents[documentName];
    }

    public static async Task<Dictionary<string, JsonNode>> GetDocumentsAsync(
        Action<WebApplicationBuilder> configureServices,
        Action<WebApplication> mapEndpoints,
        IEnumerable<string> documentNames,
        CancellationToken cancellationToken,
        Action<WebApplication>? configurePipeline = null,
        string? applicationName = null
    )
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ApplicationName = applicationName });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        // The Headless web JSON options read numbers from strings, which is what makes the native generator
        // describe numbers as integer-or-string unions.
        builder.Services.ConfigureHttpJsonOptions(options =>
            JsonConstants.ConfigureWebJsonOptions(options.SerializerOptions)
        );
        builder.Services.AddAuthentication();
        builder
            .Services.AddAuthorizationBuilder()
            .AddPolicy("orders.read", policy => policy.RequireClaim("scope", "orders.read"));
        configureServices(builder);

        await using var app = builder.Build();
        app.UseRouting();
        // Middleware that must sit between routing and authentication, such as tenant catalog resolution.
        configurePipeline?.Invoke(app);
        app.UseAuthentication();
        app.UseAuthorization();
        mapEndpoints(app);
        app.MapOpenApi().AllowAnonymous();

        await app.StartAsync(cancellationToken);

        try
        {
            using var client = app.GetTestClient();
            var documents = new Dictionary<string, JsonNode>(StringComparer.Ordinal);

            foreach (var documentName in documentNames)
            {
                using var response = await client.GetAsync($"/openapi/{documentName}.json", cancellationToken);
                var json = await response.Content.ReadAsStringAsync(cancellationToken);
                response.IsSuccessStatusCode.Should().BeTrue(json);
                documents[documentName] = JsonNode.Parse(json)!;
            }

            return documents;
        }
        finally
        {
            await app.StopAsync(cancellationToken);
        }
    }

    /// <summary>
    /// The exact status keys of a <c>responses</c> object, without the <c>4XX</c>/<c>5XX</c> ranges every operation
    /// carries; the ranges are pinned once in <c>ProblemResponseRangeDocumentTests</c>.
    /// </summary>
    public static string[] ExactStatusCodes(this JsonNode responses)
    {
        return [.. responses.AsObject().Select(x => x.Key).Where(key => !key.EndsWith("XX", StringComparison.Ordinal))];
    }

    public static JsonNode Operation(this JsonNode document, string path, string method)
    {
        var operation = document["paths"]?[path]?[method];
        operation.Should().NotBeNull($"the document should describe {method.ToUpperInvariant()} {path}");

        return operation!;
    }

    public static JsonNode Schema(this JsonNode document, string name)
    {
        var schema = document["components"]?["schemas"]?[name];
        schema.Should().NotBeNull($"the document should publish the {name} component");

        return schema!;
    }

    public static string[] Required(this JsonNode schema)
    {
        return schema["required"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
    }

    public static string[] Types(this JsonNode schema)
    {
        return schema["type"] switch
        {
            JsonArray array => [.. array.Select(x => x!.GetValue<string>())],
            JsonValue value => [value.GetValue<string>()],
            _ => [],
        };
    }

    /// <summary>Asserts the node equals <paramref name="expected"/> as JSON, so escaping and member order do not matter.</summary>
    public static void ShouldBeJson(this JsonNode? node, [StringSyntax(StringSyntaxAttribute.Json)] string expected)
    {
        JsonNode.DeepEquals(node, JsonNode.Parse(expected)).Should().BeTrue(node?.ToJsonString());
    }

    public static JsonNode Parameter(this JsonNode operation, string name)
    {
        var parameter = operation["parameters"]
            ?.AsArray()
            .FirstOrDefault(x => string.Equals((string?)x?["name"], name, StringComparison.Ordinal));
        parameter.Should().NotBeNull($"the operation should declare the '{name}' parameter");

        return parameter!;
    }
}
