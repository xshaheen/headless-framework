# Headless.Search.PostgreSql

Builds Arabic search keys in PostgreSQL, with the same rules as the C# normalizer.

## Why use this package

Ships PostgreSQL `pg_trgm` session word-similarity threshold configuration, readiness/health checks (catching missing `pg_trgm`, `LC_CTYPE = 'C'`, and missing search functions), and the immutable `ar_norm_v1` Arabic search function as a schema-runner step, with no EF Core dependency. EF Core apps add `Headless.Search.PostgreSql.EntityFramework` for trigram index, query, ranking, and Arabic key helpers.

## Install

```bash
dotnet add package Headless.Search.PostgreSql
```

## Documentation

- [Headless Framework](https://github.com/xshaheen/headless-framework#readme)
- [Search guide](https://github.com/xshaheen/headless-framework/blob/main/docs/llms/search.md#headlesssearchpostgresql)
