// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Text.Json;
using Headless;
using Headless.Api;
using Mediator;
using Microsoft.AspNetCore.Mvc;

namespace ConformanceHost;

/// <summary>
/// The request shapes a business API is mostly made of: a paged query, a conditional write that takes its id from the
/// route, a write with no body, a multipart form with untouched inputs, a localized lookup, and a file download.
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

        customers.MapGetRequest<ListCustomers, CustomerPage>("");
        customers.MapGetLocaleValues<CustomerStatus>("/statuses");
        customers.MapGetRequest<GetCustomer, CustomerView>("/{id:guid}").WithOperationId(_GetCustomerOperationId);

        customers.MapPostRequest<CreateCustomer, CustomerView>("", customer => $"/customers/{customer.Id}");

        customers
            .MapPutRequestFromParameters<UpdateCustomer, CustomerView>("/{id:guid}")
            .RequireIfMatch()
            .WithEntityTagSource(_GetCustomerOperationId);

        // The archive must not stop halfway when the client goes away.
        customers.MapPostRequestFromParameters<ArchiveCustomer>("/{id:guid}/archive").RunToCompletion();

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
            .DisableAntiforgery();

        customers.MapGet("/{id:guid}/export", (Guid id, CustomerStore store) =>
        {
            var customer = store.Get(id);
            var content = JsonSerializer.SerializeToUtf8Bytes(customer, JsonSerializerOptions.Web);

            return TypedResults.File(content, "application/json", $"customer-{customer.Id:N}.json");
        });
    }
}

/// <summary><paramref name="Page"/> has a default, and the other values may be left out.</summary>
public sealed record ListCustomers(string? Search, int? Size, string[] Tags, int Page = 1) : IRequest<CustomerPage>;

public sealed record GetCustomer(Guid Id) : IRequest<CustomerView>;

public sealed record CreateCustomer(string Name, string[] Tags) : IRequest<CustomerView>;

/// <summary>The id comes from the route, and <paramref name="Details"/> is the JSON body.</summary>
public sealed record UpdateCustomer(Guid Id, CustomerDetails Details) : IRequest<CustomerView>;

public sealed record ArchiveCustomer(Guid Id) : IRequest;

public sealed class CustomerDocument
{
    public required string Title { get; init; }

    public string? Note { get; init; }

    public required IFormFile File { get; init; }
}

public sealed record DocumentView(Guid CustomerId, string Title, string? Note, string FileName, long Length);

/// <summary>
/// Answers the customer messages. An application registers its mediator instead, whose source generator writes this
/// dispatch.
/// </summary>
public sealed class CustomerSender(CustomerStore store, IIfMatchContext ifMatch) : ISender
{
    public ValueTask<TResponse> Send<TResponse>(IQuery<TResponse> query, CancellationToken cancellationToken = default)
    {
        return _Answer<TResponse>(query);
    }

    public ValueTask<TResponse> Send<TResponse>(
        ICommand<TResponse> command,
        CancellationToken cancellationToken = default
    )
    {
        return _Answer<TResponse>(command);
    }

    public ValueTask<TResponse> Send<TResponse>(
        IRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
    {
        return _Answer<TResponse>(request);
    }

    public ValueTask<object?> Send(object message, CancellationToken cancellationToken = default)
    {
        return ValueTask.FromResult<object?>(_Handle(message));
    }

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
        IStreamQuery<TResponse> query,
        CancellationToken cancellationToken = default
    )
    {
        throw _NoStreams();
    }

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
        IStreamRequest<TResponse> request,
        CancellationToken cancellationToken = default
    )
    {
        throw _NoStreams();
    }

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(
        IStreamCommand<TResponse> command,
        CancellationToken cancellationToken = default
    )
    {
        throw _NoStreams();
    }

    public IAsyncEnumerable<object?> CreateStream(object message, CancellationToken cancellationToken = default)
    {
        throw _NoStreams();
    }

    private ValueTask<TResponse> _Answer<TResponse>(object message)
    {
        return ValueTask.FromResult((TResponse)_Handle(message));
    }

    private object _Handle(object message)
    {
        switch (message)
        {
            case ListCustomers list:
                return store.List(list);
            case GetCustomer get:
                return store.Get(get.Id);
            case CreateCustomer create:
                return store.Create(new CustomerDetails(create.Name, create.Tags));
            case UpdateCustomer update:
                return store.Update(update.Id, ifMatch.GetRequiredEntityTag(), current =>
                    current with
                    {
                        Name = update.Details.Name,
                        Tags = update.Details.Tags,
                    }
                );
            case ArchiveCustomer archive:
                store.Update(archive.Id, expected: null, static current =>
                    current with
                    {
                        Status = CustomerStatus.Archived,
                    }
                );

                return Unit.Value;
            default:
                throw new InvalidOperationException($"No handler answers {message.GetType().Name}.");
        }
    }

    private static NotSupportedException _NoStreams() => new("The host streams no message.");
}
