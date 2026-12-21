// Copyright (c) Mahmoud Shaheen. All rights reserved.

using Microsoft.Extensions.DependencyInjection;

namespace Headless.Tabular.Storage;

/// <summary>Provider registration hook implemented by InMemory, PostgreSQL, and SQL Server tabular import packages.</summary>
internal interface ITabularProviderOptionsExtension
{
    void AddServices(IServiceCollection services);
}
