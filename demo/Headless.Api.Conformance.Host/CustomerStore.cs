// Copyright (c) Mahmoud Shaheen. All rights reserved.

using System.Collections.Concurrent;
using Headless;
using Headless.Api;
using Headless.Primitives;

namespace ConformanceHost;

/// <summary>Customers held in memory, each with a version its writes are conditional on.</summary>
public sealed class CustomerStore
{
    /// <summary>The code of the error every read of a missing customer throws.</summary>
    public const string NotFoundCode = "customer:not_found";

    private readonly ConcurrentDictionary<Guid, CustomerView> _customers = new();
    private readonly Lock _writeLock = new();

    public CustomerView Create(CustomerDetails details)
    {
        var customer = new CustomerView(
            Guid.CreateVersion7(),
            details.Name,
            details.Tags,
            CustomerStatus.Active,
            Version: 1
        );
        _customers[customer.Id] = customer;

        return customer;
    }

    public CustomerView Get(Guid id) =>
        _customers.GetValueOrDefault(id) ?? throw Error.NotFound(NotFoundCode, "The customer does not exist.");

    public CustomerPage List(ListCustomers query)
    {
        const int defaultSize = 20;
        var size = query.Size ?? defaultSize;

        var matches = _customers
            .Values.Where(x =>
                (query.Search is null || x.Name.Contains(query.Search, StringComparison.OrdinalIgnoreCase))
                && query.Tags.All(tag => x.Tags.Contains(tag, StringComparer.Ordinal))
            )
            .OrderBy(x => x.Id)
            .ToList();

        return new CustomerPage([.. matches.Skip((query.Page - 1) * size).Take(size)], query.Page, size, matches.Count);
    }

    /// <summary>Changes the customer when <paramref name="expected"/> is its current tag or is not given.</summary>
    /// <exception cref="PreconditionFailedException">The customer changed since the caller read the tag.</exception>
    public CustomerView Update(Guid id, EntityTag? expected, Func<CustomerView, CustomerView> change)
    {
        lock (_writeLock)
        {
            var current = Get(id);

            if (expected is not null && current.GetEntityTag() != expected)
            {
                throw Error.PreconditionFailed();
            }

            var updated = change(current) with { Version = current.Version + 1 };
            _customers[id] = updated;

            return updated;
        }
    }
}

public enum CustomerStatus
{
    [Locale("en", "Active")]
    [Locale("ar", "نشط")]
    Active,

    [Locale("en", "Archived")]
    [Locale("ar", "مؤرشف")]
    Archived,
}

public sealed record CustomerDetails(string Name, string[] Tags);

/// <summary>A customer as the API returns it; its entity tag is its version.</summary>
public sealed record CustomerView(Guid Id, string Name, string[] Tags, CustomerStatus Status, uint Version)
    : IHasEntityTag
{
    public EntityTag GetEntityTag() => EntityTag.FromUInt32(Version);
}

public sealed record CustomerPage(IReadOnlyList<CustomerView> Items, int Page, int Size, int Total);
