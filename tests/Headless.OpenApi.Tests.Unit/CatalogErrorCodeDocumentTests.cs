// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json.Nodes;
using Headless.Api;
using Headless.OpenApi;
using Headless.Primitives;
using Headless.Testing.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Tests;

[assembly: ResourceCatalog(typeof(TicketErrorsCatalog))]

namespace Tests;

public sealed class CatalogErrorCodeDocumentTests : TestBase
{
    [Fact]
    public async Task should_document_each_code_under_the_status_of_its_catalog_kind()
    {
        var document = await OpenApiTestHost.GetDocumentAsync(
            builder =>
            {
                builder
                    .Services.AddControllers()
                    .ConfigureApplicationPartManager(manager =>
                        manager.FeatureProviders.Add(new SingleControllerFeatureProvider(typeof(MvcTicketsController)))
                    );
                builder.Services.AddHeadlessOpenApi();
            },
            app =>
            {
                app.MapControllers();
                app.MapGroup("/tickets")
                    .AllowAnonymous()
                    .ProducesErrorCodes(TicketErrorsCatalog.Gone)
                    .MapPost("/", () => TypedResults.NoContent())
                    .ProducesErrorCodes(TicketErrorsCatalog.Taken, GeneralErrors.Codes.ConcurrencyFailure)
                    // A status the endpoint names wins over the kind.
                    .ProducesErrorCode(StatusCodes.Status423Locked, TicketErrorsCatalog.Taken);
            },
            "v1",
            AbortToken
        );

        var mapped = document.Operation("/tickets", "post");
        _Codes(mapped)
            .Should()
            .Equal(
                (404, TicketErrorsCatalog.Gone),
                (409, GeneralErrors.Codes.ConcurrencyFailure),
                (409, TicketErrorsCatalog.Taken),
                (423, TicketErrorsCatalog.Taken)
            );
        mapped["responses"]!["423"].Should().NotBeNull();

        var action = document.Operation("/mvc/tickets", "post");
        _Codes(action).Should().Equal((404, TicketErrorsCatalog.Gone), (409, TicketErrorsCatalog.Taken));
    }

    [Theory]
    [InlineData("tickets:in_no_catalog")]
    [InlineData(TicketErrorsCatalog.WithoutKind)]
    [InlineData(TicketErrorsCatalog.OfTwoKinds)]
    public async Task should_refuse_a_code_whose_catalogs_give_it_no_single_kind(string code)
    {
        var read = () =>
            OpenApiTestHost.GetDocumentAsync(
                builder => builder.Services.AddHeadlessOpenApi(),
                app =>
                    app.MapPost("/tickets", () => TypedResults.NoContent()).AllowAnonymous().ProducesErrorCodes(code),
                "v1",
                AbortToken
            );

        (await read.Should().ThrowAsync<InvalidOperationException>()).WithMessage(
            $"'POST /tickets' declares the error code '{code}' without a status*ProducesErrorCode(StatusCodes.*"
        );
    }

    [Fact]
    public void should_refuse_a_declaration_without_a_code()
    {
        var builder = WebApplication.CreateBuilder().Build().MapGroup("/tickets");

        builder.Invoking(group => group.ProducesErrorCodes()).Should().Throw<ArgumentException>();
        builder.Invoking(group => group.ProducesErrorCodes("tickets:gone", " ")).Should().Throw<ArgumentException>();
    }

    private static List<(int Status, string Code)> _Codes(JsonNode operation)
    {
        return
        [
            .. operation["x-headless-problem-codes"]!
                .AsArray()
                .Select(entry => ((int)entry!["status"]!, (string)entry["code"]!)),
        ];
    }
}

[ApiController]
[Route("mvc/tickets")]
[ProducesErrorCode(TicketErrorsCatalog.Gone)]
internal sealed class MvcTicketsController : ControllerBase
{
    [HttpPost]
    [ProducesErrorCode(TicketErrorsCatalog.Taken)]
    public IActionResult Take() => NoContent();
}

internal sealed class TicketErrorsCatalog : IResourceCatalog
{
    public const string Gone = "tickets:gone";

    public const string Taken = "tickets:taken";

    public const string WithoutKind = "tickets:without_kind";

    public const string OfTwoKinds = "tickets:of_two_kinds";

    public IReadOnlyList<ResourceCatalogEntry> Entries { get; } =
    [
        _Entry(Gone, nameof(Gone), ResourceCatalogErrorKind.NotFound),
        _Entry(Taken, nameof(Taken), ResourceCatalogErrorKind.Conflict),
        _Entry(WithoutKind, nameof(WithoutKind), kind: null),
        _Entry(OfTwoKinds, nameof(OfTwoKinds), ResourceCatalogErrorKind.Conflict),
        _Entry(OfTwoKinds, nameof(OfTwoKinds), ResourceCatalogErrorKind.NotFound),
    ];

    private static ResourceCatalogEntry _Entry(string code, string name, ResourceCatalogErrorKind? kind) =>
        new(
            code,
            ResourceCatalogKind.Error,
            "Headless.OpenApi.Tests.Unit",
            "Tests.TicketErrorsCatalog",
            name,
            "TicketErrors",
            Params: [],
            ErrorKind: kind
        );
}
