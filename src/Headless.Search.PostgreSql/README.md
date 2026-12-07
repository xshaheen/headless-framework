# Headless.Search.PostgreSql

PostgreSQL `pg_trgm` runtime helpers, readiness checks, and immutable SQL search normalization functions compiled from `SearchRuleSet`.

## Why use this package

Ships PostgreSQL `pg_trgm` session word-similarity threshold configuration, readiness/health checks (catching missing `pg_trgm`, `LC_CTYPE = 'C'`, and missing search functions), a generic `SearchRuleSet`-to-SQL compiler (`PostgreSqlSearchFunction` / `AddSearchFunction`), and the opt-in `ar_norm_v1` Arabic search function (`AddArabicSearch`), with no EF Core dependency. EF Core apps add `Headless.Search.PostgreSql.EntityFramework` for trigram index, normalized-key, query, ranking, and migration helpers.

## Install

```bash
dotnet add package Headless.Search.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Search guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/search.md#headlesssearchpostgresql)
