# Headless.Tabular.Imports.InMemory

In-process (single-instance) import-run ledger provider for `Headless.Tabular.Imports` using `RowLeaseRules` with zero SQL dependencies.

```bash
dotnet add package Headless.Tabular.Imports.InMemory
```

```csharp
builder.Services.AddHeadlessTabularImports(tabular =>
{
    tabular.UseInMemory();
    tabular.AddImportHandler<MyHandler, MyRow>("items");
});
```
