// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.EntityFrameworkCore;

namespace Tests;

/// <summary>A relational tabular fixture whose database an EF Core context can also reach.</summary>
public interface IEntityFrameworkTabularImportFixture : ITabularImportFixture
{
    /// <summary>Points <paramref name="options" /> at the import store's database.</summary>
    void ConfigureDbContext(DbContextOptionsBuilder options, bool retryOnFailure);
}
