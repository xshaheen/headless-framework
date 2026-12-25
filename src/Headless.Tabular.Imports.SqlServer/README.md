# Headless.Tabular.Imports.SqlServer

SQL Server import-run ledger provider for `Headless.Tabular.Imports`: `SchemaContribution` for `TabularImportRuns`, `TabularImportRunGenerations`, and `TabularImportRowResults`, fenced row leases, atomic `unit.Tabular` chunk checkpoints, and database-clock expiry sweep.

```bash
dotnet add package Headless.Tabular.Imports.SqlServer
```

```csharp
builder.Services.AddSqlServerSql(connectionString);
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UseSqlServer();
    tabular.AddImportHandler<MyHandler, MyRow>("items");
});
```
