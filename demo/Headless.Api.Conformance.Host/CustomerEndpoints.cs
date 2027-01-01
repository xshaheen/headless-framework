// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless;
using Headless.Api;
using Headless.Mediator;
using Headless.Primitives;
using Microsoft.AspNetCore.Mvc;

namespace ConformanceHost;

/// <summary>
/// The request shapes a business API is mostly made of: a paged query, a conditional write that takes its id from the
/// route, a write with no body, work that continues after its 202, a multipart form with untouched inputs, a localized
/// lookup, and a file download.
/// </summary>
public sealed class CustomerEndpoints : IEndpointGroup
{
    private const string _GetCustomerOperationId = "GetCustomersById";

    public static void Map(IEndpointRouteBuilder endpoints)
    {
        var customers = endpoints
            .MapGroup("/customers")
            .RequireAuthorization()
            .RequireCors(HeadlessCorsConstants.RestrictedCors)
            .WithEntityTag();

        customers.MapGet<ListCustomers>("");
        customers.MapGetLocaleValues<CustomerStatus>("/statuses");
        customers
            .MapGet<GetCustomer>("/{id:guid}")
            .WithOperationId(_GetCustomerOperationId)
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);

        customers.MapPost<CreateCustomer>("").Created((CustomerView customer) => $"/customers/{customer.Id}");

        customers
            .MapPut<UpdateCustomer>("/{id:guid}")
            .RequireIfMatch()
            .WithEntityTagSource(_GetCustomerOperationId)
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);

        // The archive must not stop halfway when the client goes away.
        customers
            .MapPost<ArchiveCustomer>("/{id:guid}/archive")
            .RunToCompletion()
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);

        customers
            .MapPost<PrepareCustomerExport>("/{id:guid}/export")
            .Accepted((CustomerExport export) => $"/customers/{export.CustomerId}/export")
            .WithDataEnvelope()
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);

        // The client sends a bearer token, never a cookie, so the form needs no antiforgery token.
        customers
            .MapPost("/{id:guid}/documents", (Guid id, [FromForm] CustomerDocument document, CustomerStore store) =>
            {
                var customer = store.Get(id);

                return TypedResults.Ok(
                    new DocumentView(
                        customer.Id,
                        document.Title,
                        document.Note,
                        document.File.FileName,
                        document.File.Length
                    )
                );
            })
            .TreatBlankFormValuesAsMissing()
            .DisableAntiforgery()
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);

        customers
            .MapGet("/{id:guid}/export", (Guid id, CustomerStore store) =>
            {
                var customer = store.Get(id);
                var content = JsonSerializer.SerializeToUtf8Bytes(customer, JsonSerializerOptions.Web);

                return TypedResults.File(content, "application/json", $"customer-{customer.Id:N}.json");
            })
            .ProducesErrorCode(StatusCodes.Status404NotFound, CustomerStore.NotFoundCode);
    }
}

/// <summary><paramref name="Page"/> has a default, and the other values may be left out.</summary>
public sealed record ListCustomers(string? Search, int? Size, string[] Tags, int Page = 1)
    : IRequest<Result<CustomerPage>>;

public sealed record GetCustomer(Guid Id) : IRequest<Result<CustomerView>>;

public sealed record CreateCustomer(string Name, string[] Tags) : IRequest<Result<CustomerView>>;

/// <summary>The id comes from the route, and the rest is the JSON body.</summary>
public sealed record UpdateCustomer(Guid Id, string Name, string[] Tags) : IRequest<Result<CustomerView>>;

public sealed record ArchiveCustomer(Guid Id) : IRequest;

public sealed record PrepareCustomerExport(Guid Id) : IRequest<Result<CustomerExport>>;

public sealed record CustomerExport(Guid CustomerId);

public sealed class CustomerDocument
{
    public required string Title { get; init; }

    public string? Note { get; init; }

    public required IFormFile File { get; init; }
}

public sealed record DocumentView(Guid CustomerId, string Title, string? Note, string FileName, long Length);

public sealed class ListCustomersHandler(CustomerStore store) : IRequestHandler<ListCustomers, Result<CustomerPage>>
{
    public ValueTask<Result<CustomerPage>> HandleAsync(ListCustomers request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Result<CustomerPage>>(store.List(request));
}

public sealed class GetCustomerHandler(CustomerStore store) : IRequestHandler<GetCustomer, Result<CustomerView>>
{
    public ValueTask<Result<CustomerView>> HandleAsync(GetCustomer request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Result<CustomerView>>(store.Get(request.Id));
}

public sealed class CreateCustomerHandler(CustomerStore store) : IRequestHandler<CreateCustomer, Result<CustomerView>>
{
    public ValueTask<Result<CustomerView>> HandleAsync(CreateCustomer request, CancellationToken cancellationToken) =>
        ValueTask.FromResult<Result<CustomerView>>(store.Create(new CustomerDetails(request.Name, request.Tags)));
}

public sealed class UpdateCustomerHandler(CustomerStore store, IIfMatchContext ifMatch)
    : IRequestHandler<UpdateCustomer, Result<CustomerView>>
{
    public ValueTask<Result<CustomerView>> HandleAsync(UpdateCustomer request, CancellationToken cancellationToken)
    {
        var customer = store.Update(request.Id, ifMatch.GetRequiredEntityTag(), current =>
            current with
            {
                Name = request.Name,
                Tags = request.Tags,
            }
        );

        return ValueTask.FromResult<Result<CustomerView>>(customer);
    }
}

public sealed class ArchiveCustomerHandler(CustomerStore store) : IRequestHandler<ArchiveCustomer>
{
    public ValueTask<Result> HandleAsync(ArchiveCustomer request, CancellationToken cancellationToken)
    {
        store.Update(request.Id, expected: null, static current => current with { Status = CustomerStatus.Archived });

        return ValueTask.FromResult(Result.Success);
    }
}

/// <summary>Stands in for a handler that enqueues a job, because this host runs none.</summary>
public sealed class PrepareCustomerExportHandler(CustomerStore store)
    : IRequestHandler<PrepareCustomerExport, Result<CustomerExport>>
{
    public ValueTask<Result<CustomerExport>> HandleAsync(
        PrepareCustomerExport request,
        CancellationToken cancellationToken
    ) => ValueTask.FromResult<Result<CustomerExport>>(new CustomerExport(store.Get(request.Id).Id));
}
