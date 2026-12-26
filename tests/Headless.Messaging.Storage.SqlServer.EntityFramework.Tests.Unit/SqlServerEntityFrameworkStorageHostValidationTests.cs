// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Headless.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Tests;

public sealed class SqlServerEntityFrameworkStorageHostValidationTests : MessagingHostValidationTestsBase
{
    protected override void Configure(MessagingSetupBuilder setup)
    {
        setup.UseInMemory();
        setup.UseSqlServerEntityFramework<ValidationDbContext>();
    }

    protected override void RegisterDependencies(IServiceCollection services)
    {
        services.AddDbContext<ValidationDbContext>(options => options.UseSqlServer("Server=localhost;Database=test"));
    }

    private sealed class ValidationDbContext(DbContextOptions<ValidationDbContext> options) : DbContext(options);
}
