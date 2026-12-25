# Headless.Tabular.Imports.PostgreSql

PostgreSQL import-run ledger provider for `Headless.Tabular.Imports`: `SchemaContribution` for `tabular_import_runs`, `tabular_import_run_generations`, and `tabular_import_row_results`, fenced row leases, atomic `unit.Tabular` chunk checkpoints, and database-clock expiry sweep.

```bash
dotnet add package Headless.Tabular.Imports.PostgreSql
```

```csharp
builder.Services.AddPostgreSqlSql(connectionString);
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UsePostgreSql();
    tabular.AddImportHandler<MyHandler, MyRow>("items");
});
```
